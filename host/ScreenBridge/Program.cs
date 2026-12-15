using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if(args.SequenceEqual([CaptureService.ServiceSwitch]))
            return CaptureService.RunServiceHost();
        if(args.SequenceEqual([CaptureService.UninstallSwitch]))
            return CaptureService.Uninstall();
        if(SelfUpdateManager.TryRunSelfUpdate(args) is { } updateExit)
            return updateExit;
        if(args.SequenceEqual(["--setup-environment"]))
        {
            var dataFolder=DefaultDataFolder();
            try
            {
                new SetupPayload(dataFolder).PrepareInstalledEnvironmentAsync().GetAwaiter().GetResult();
            }
            catch(Exception error) when(error is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                try
                {
                    Directory.CreateDirectory(dataFolder);
                    File.WriteAllText(Path.Combine(dataFolder,"setup-environment.log"),$"{DateTimeOffset.Now:O} {error.GetType().Name}: {error.Message}{Environment.NewLine}");
                }
                catch { }
            }
            return 0;
        }
        if(args.Length==2&&args[0] is DriverSetup.InstallSwitch or DriverSetup.NetworkSwitch)
            return DriverSetup.InstallElevated(args[1],args[0]==DriverSetup.InstallSwitch);
        if (args.FirstOrDefault() == VirtualDisplaySetup.GpuSwitch)
            return args switch
            {
                [_, "default"] => VirtualDisplaySetup.ConfigureGpuPreference(null),
                [_, "name", var name] => VirtualDisplaySetup.ConfigureGpuPreference(name),
                _ => 87
            };
        if(args.Length>=2&&args[0] is VirtualDisplaySetup.Switch or VirtualDisplaySetup.EnableSwitch)
        {
            if(!int.TryParse(args[1],out var count)||args.Length>34)return 87;
            var modes=new List<Mode>();
            foreach(var argument in args.Skip(2))
            {
                if(!VirtualDisplaySetup.TryParseMode(argument,out var mode))return 87;
                modes.Add(mode);
            }
            return VirtualDisplaySetup.Configure(count,modes,enable:args[0]==VirtualDisplaySetup.EnableSwitch);
        }
        if(args.Length>1&&args[0]==DriverSetup.OutputNetworkSwitch)
        {
            foreach(var capture in args.Skip(1))
            {
                var result=DriverSetup.InstallElevated(capture,installDriver:false);
                if(result!=0)return result;
            }
            return 0;
        }
        if (args.Length > 0 && args[0] == "--desktop-session")
            return RunDesktopSession(args.Skip(1).ToArray());
        ApplicationConfiguration.Initialize();
        if(args.SequenceEqual(["--restore-physical-primary"]))
            return RestorePhysicalPrimary();
        using var activate=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\ScreenBridge-Activate");
        EventWaitHandle? exitUpdateGate=null;
        using(var instance=new Mutex(true,@"Local\ScreenBridge",out var firstInstance))
        {
            if(!firstInstance)
            {
                activate.Set();
                return 0;
            }
            var dataFolder=DefaultDataFolder();
            MigrateLegacySettings(dataFolder);
            using var window=new MainWindow(dataFolder,args.Contains(LaunchAtSignIn.Switch),activate);
            Application.Run(window);
            exitUpdateGate=window.TakeExitUpdateGate();
        }
        if(exitUpdateGate is not null)
        {
            exitUpdateGate.Set();
            exitUpdateGate.Dispose();
        }
        return 0;
    }

    internal static string DefaultDataFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge");

    static int RestorePhysicalPrimary()
    {
        if(System.Diagnostics.Process.GetCurrentProcess().SessionId==0)return 5;
        static void Report(string status)
        {
            try
            {
                Directory.CreateDirectory(DefaultDataFolder());
                File.WriteAllText(Path.Combine(DefaultDataFolder(),"primary-recovery.log"),$"{DateTimeOffset.Now:O} {status}\n");
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var restored=WindowsDisplay.EnsurePhysicalPrimary().GetAwaiter().GetResult();
            var main=WindowsDisplay.FindPhysicalDisplays(false).FirstOrDefault(p=>p.Primary)??throw WindowsDisplay.PrimaryUnavailable();
            Report($"restored={restored} physical={main.Bounds.Width}x{main.Bounds.Height} secondary={WindowsDisplay.FindVirtualDisplays(false).Count}");
            MessageBox.Show(restored
                ? Text("已恢复实体主屏。请在控制端重新连接所选分区。", "Physical primary display restored. Reconnect the selected region in the controller.")
                : Text("实体屏已经是主屏。", "The physical display is already primary."), "ScreenBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch(InvalidOperationException error)
        {
            Report("unverified");
            MessageBox.Show(error.Message,"ScreenBridge",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return 1;
        }
    }

    internal static void MigrateLegacySettings(string targetFolder)
    {
        var legacy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WyseHost");
        if(!Directory.Exists(legacy)||Directory.Exists(Path.Combine(targetFolder,"receivers"))||File.Exists(Path.Combine(targetFolder,"device.json")))
            return;
        try
        {
            Directory.CreateDirectory(targetFolder);
            foreach(var file in Directory.EnumerateFiles(legacy))
            {
                var name=Path.GetFileName(file);
                if(name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))continue;
                var destination=Path.Combine(targetFolder,name);
                if(!File.Exists(destination))File.Copy(file,destination);
            }
            foreach(var dir in Directory.EnumerateDirectories(legacy))
            {
                var name=Path.GetFileName(dir);
                var destination=Path.Combine(targetFolder,name);
                if(Directory.Exists(destination))continue;
                CopyDirectory(dir,destination);
            }
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
    }

    static void CopyDirectory(string source,string destination)
    {
        Directory.CreateDirectory(destination);
        foreach(var file in Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories))
        {
            var dest=Path.Combine(destination,Path.GetRelativePath(source,file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file,dest,overwrite:false);
        }
    }
}

sealed partial class MainWindow : Form
{
    static readonly Icon BrandIcon=ReadBrandIcon();

    readonly ComboBox _layoutMode=new DarkComboBox{Width=220};
    readonly ComboBox _profiles=new DarkComboBox{Width=440};
    readonly CheckBox _experimental=new PlanSwitch();
    readonly Label _status=new(){AutoSize=true}, _dpi=new(){AutoSize=true,Margin=new Padding(0,3,0,0)};
    readonly Label _hostStatus=new(){AutoSize=true,Margin=new Padding(0,2,0,1)};
    readonly Label _actionStatus=new(){AutoSize=true,ForeColor=Color.DarkRed};
    readonly ComboBox _idleTimeout=new DarkComboBox{Width=124};
    readonly Label _idleLabel=new(){AutoSize=true,Margin=new Padding(0,7,10,0)};
    static readonly int[] IdleOptions=[60,120,300,600,0];
    bool _loadingIdle;
    readonly NotifyIcon _tray=new(){Icon=BrandIcon,Visible=true};
    readonly System.Windows.Forms.Timer _timer=new(){Interval=2000};
    readonly System.Windows.Forms.Timer _privacyTimer=new(){Interval=500};
    readonly List<Action> _translate=[];
    readonly List<Button> _actionButtons=[];
    readonly StreamRecovery _recovery=new();
    readonly ManagedCapture _capture;
    readonly DisplayReservations _reservations=new();
    readonly Dictionary<string,MultiDisplay> _outputControllers=new(StringComparer.Ordinal);
    readonly Dictionary<string,BoxClient> _pairedReceivers=new(StringComparer.Ordinal);
    readonly MultiDisplay _unselected;
    MultiDisplay _multi=>_client is not null&&_outputControllers.TryGetValue(_client.Address.ToString(),out var controller)?controller:_unselected;
    RegisteredWaitHandle? _activateRegistration;
    ContextMenuStrip? _trayMenu;
    Image? _brandImage;
    Font? _baseFont;
    Font? _titleFont;
    int _handledWakeSequence;
    bool _wakePollPending;
    CancellationTokenSource? _idleReceiverPoll;
    int _handledUnlockSequence;
    long _unlockGraceUntil;
    bool _cleanedUp;
    bool _allowExit;
    bool _trayCloseTipShown;

    readonly DisplayGrid _outputList=new(){Width=580,Height=156,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
        AllowUserToResizeRows=false,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor=Color.White,BorderStyle=BorderStyle.FixedSingle,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};

    readonly CheckBox _signIn=new PlanSwitch(), _followPower=new PlanSwitch();
    readonly ReceiverPreferenceStore _preferences;
    readonly DisplayLayoutStore _layoutStore;
    readonly SemaphoreSlim _topologyLock=new(1,1);
    readonly WindowsPower _windowsPower=new();
    readonly SemaphoreSlim _powerSync=new(1,1);
    bool _pendingLayoutApply;
    readonly HashSet<string> _resumePending=new(StringComparer.Ordinal);
    readonly HashSet<string> _unverifiedPlans=new(StringComparer.Ordinal);
    readonly ReceiverPowerDelivery _powerDelivery=new();
    readonly Dictionary<string,long> _resumeRetry=new(StringComparer.Ordinal);
    readonly bool _launchHidden;
    bool _renderingOutputs;
    bool _outputCapability;
    bool ReceiverPlaybackBlocked => _box?.PlaybackSupported == false;

    Label? _legacyProfileLabel;
    readonly SetupPayload _setup;
    Func<string>? _statusMessage;
    Func<string>? _actionMessage;
    HostComponents.Readiness? _readiness;
    BoxClient? _client; BoxStatus? _box; WindowsDisplay.Target? _screen; Profile[] _choices=[];
    bool _busy;
    bool _waitingForAction;
    bool _desiredConnection;
    bool _legacyPlaybackPending;
    Profile? _desiredProfile;
    string? _desiredLayout;
    int _desiredVideoPort;
    BoxClient? _legacyCaptureOwner;
    string? _legacyDisplay;
    readonly string _settingsFolder;
    readonly string _path;
    readonly string _languagePath;
    public MainWindow():this(Program.DefaultDataFolder()){}

    internal MainWindow(string settingsFolder,bool signInLaunch=false,EventWaitHandle? activateSignal=null,bool desktopSession=false,string? languageOverride=null)
    {
        _settingsFolder=settingsFolder;
        _updates=new UpdateService(settingsFolder);
        _preferences=new ReceiverPreferenceStore(settingsFolder);
        _layoutStore=new DisplayLayoutStore(settingsFolder);
        _launchHidden=signInLaunch;
        _desktopSession=desktopSession;
        Icon=BrandIcon;
        _capture=new ManagedCapture(settingsFolder);
        _setup=new SetupPayload(settingsFolder);
        _unselected=new MultiDisplay(settingsFolder,_setup,_reservations);
        _path=Path.Combine(settingsFolder,"device.json");
        _languagePath=Path.Combine(settingsFolder,"language.txt");
        try { var saved=File.ReadAllText(_languagePath).Trim(); if(saved is "zh-CN" or "en") Current=saved; }
        catch(IOException){}catch(UnauthorizedAccessException){}
        if(languageOverride is not null)Current=languageOverride;
        BuildDashboard();
        if(desktopSession)_tray.Visible=false;
        if(_launchHidden){Opacity=0;ShowInTaskbar=false;}
        void Open(){if(IsDisposed)return;Opacity=1;ShowInTaskbar=true;Show();WindowState=FormWindowState.Normal;Activate();}
        if(activateSignal is not null)
        {
            _activateRegistration=ThreadPool.RegisterWaitForSingleObject(activateSignal,(_, _)=>{
                if(IsHandleCreated&&!IsDisposed)try{BeginInvoke(new Action(Open));}catch(ObjectDisposedException){}
            },null,-1,executeOnlyOnce:false);
        }
        _tray.DoubleClick+=(_,_)=>Open();_trayMenu=new ContextMenuStrip();var open=_trayMenu.Items.Add("",null,(_,_)=>Open());
        var trayConnect=_trayMenu.Items.Add("",null,async (_,_)=>{if(!_userBusy)await Act(ConnectFromTray,userAction:true);});
        var trayDisconnect=_trayMenu.Items.Add("",null,async (_,_)=>{if(_connectCancellation is { } run)run.Cancel();else if(!_userBusy)await Act(DisconnectAllAsync,userAction:true);});
        var prepare=_trayMenu.Items.Add("",null,async (_,_)=>{Open();await Act(()=>PrepareWindows(SelectedLayout,installDriver:true),userAction:true);});
        var exit=_trayMenu.Items.Add("",null,(_,_)=>{_allowExit=true;_tray.Visible=false;Application.Exit();});_tray.ContextMenuStrip=_trayMenu;
        _translate.Add(()=>{Text=_tray.Text=UiLanguage.Text("屏桥 · ScreenBridge","ScreenBridge");open.Text=UiLanguage.Text("打开","Open");trayConnect.Text=UiLanguage.Text("连接默认方案","Connect default plan");trayDisconnect.Text=UiLanguage.Text("断开","Disconnect");prepare.Text=UiLanguage.Text("一键准备 Windows","Prepare Windows");exit.Text=UiLanguage.Text("退出","Exit");UpdatePowerOptions();});
        Resize+=(_,_)=>{if(WindowState==FormWindowState.Minimized){Hide();ShowInTaskbar=false;}};
        FormClosing+=(_,e)=>{
            if(e.CloseReason==CloseReason.UserClosing&&!_allowExit&&!_windowsShuttingDown)
            {
                e.Cancel=true;
                Hide();
                ShowInTaskbar=false;
                if(!_trayCloseTipShown&&_tray.Visible)
                {
                    _trayCloseTipShown=true;
                    _tray.ShowBalloonTip(2500,UiLanguage.Text("屏桥仍在后台运行","ScreenBridge is still running"),
                        UiLanguage.Text("窗口已最小化到系统托盘，双击托盘图标可重新打开，右键可退出。","Minimized to the system tray. Double-click the tray icon to reopen, or right-click to exit."),
                        ToolTipIcon.Info);
                }
            }
        };
        FormClosed+=(_,_)=>CleanupResources();
        Shown+=async (_,_)=>await Act(async()=>{
            if(_launchHidden)Hide();
            SyncStartup();
            _readiness=await HostComponents.CheckAsync(ReceiverAddress(),VideoPort==0?47989:VideoPort);UpdateHostStatus();
            if(_pairedReceivers.Count>0)await RefreshAllReceiversAsync();
            ScheduleStartupUpdateCheck();
        });
        _timer.Tick+=async (_,_)=>{if(!_busy&&!_waitingForAction&&!_desktopActionWaiting&&(_pairedReceivers.Count>0||_resumePending.Count>0||_outputControllers.Values.Any(controller=>controller.Requested)))await Act(Poll);};
        _privacyTimer.Tick+=(_,_)=>{if(RefreshPrivacyCoverState())SyncPrivacyMonitorTimer();};
        if(!SystemInformation.HighContrast)
        {
            _actionStatus.ForeColor=ScreenBridgeTheme.Warning;
            _status.ForeColor=ScreenBridgeTheme.Muted;
        }
        _timer.Tick+=(_,_)=>{if(!_busy && !_windowsPower.Locked)_reservations.RetryCleanupIfDue();};
        LoadState();ApplyLanguage();_timer.Start();
    }

    static Icon ReadBrandIcon()
    {
        using var resource=typeof(MainWindow).Assembly.GetManifestResourceStream("ScreenBridge.Icon");
        if(resource is null)return SystemIcons.Application;
        using var icon=new Icon(resource);
        return (Icon)icon.Clone();
    }
    void SetStatus(Func<string> message)
    {
        _statusMessage=message;
        _status.Text=message();
        if(_settingsWindow.Visible&&_userBusy)_settingsStatus.Text=_status.Text;
    }
    string SelectedLayout=>_layoutMode.SelectedIndex==1?"mirror":"extend";
    int VideoPort=>_capture.Available||SetupPayload.Bundled?ManagedCapture.VideoPort:0;
    void ApplyLanguage(){foreach(var translate in _translate)translate();UpdateOutputList();UpdateDpi();UpdateHostStatus();RefreshUpdateUi();_actionStatus.Text=_actionMessage?.Invoke()??"";_status.Text=_statusMessage?.Invoke()??"";}
    IPAddress? ReceiverAddress()=>_client?.Address;

    internal void ForceCloseForTest()
    {
        _allowExit=true;
        Close();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowChrome.Apply(this);
        _windowsPower.Register(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _windowsPower.Dispose();
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing)CleanupResources();
        base.Dispose(disposing);
    }

    void CleanupResources()
    {
        if(_cleanedUp)return;
        _cleanedUp=true;
        _configurationLifetime.Cancel();
        _connectCancellation?.Cancel();
        try { _touchRun?.Cancel(); } catch (ObjectDisposedException) { }
        _activateRegistration?.Unregister(null);_activateRegistration=null;
        _timer.Stop();_timer.Dispose();
        _privacyTimer.Stop();_privacyTimer.Dispose();
        Task.WhenAll(_pairedReceivers.Values.Select(client=>ReleaseReceiverLease(client,TimeSpan.FromSeconds(1))))
            .GetAwaiter().GetResult();
        _windowsPower.Dispose();
        _tray.Visible=false;_tray.Dispose();
        _trayMenu?.Dispose();
        DisplayIdentifyOverlay.DismissAll();
        _dashboardTips.Dispose();
        _settingsWindow?.Dispose();
        _brandImage?.Dispose();
        _receiverRowBoldFont?.Dispose();
        _titleFont?.Dispose();
        _baseFont?.Dispose();
        _capture.Dispose();
        ReleaseLegacyDisplay();
        _unselected.Dispose();
        foreach(var controller in _outputControllers.Values)controller.Dispose();
        foreach(var client in _pairedReceivers.Values)client.Dispose();
        _updates?.Dispose();
        _topologyLock.Dispose();
        _virtualDisplaySetupLock.Dispose();
        _displaySession?.Dispose();
        _powerSync.Dispose();
    }

    protected override void WndProc(ref Message message)
    {
        if(message.Msg==0x0011)_windowsShuttingDown=true;
        else if(message.Msg==0x0016)_windowsShuttingDown=message.WParam!=IntPtr.Zero;
        if(message.Msg is 0x007E or 0x0219)MultiDisplay.InvalidateTopologyCache();
        if (_windowsPower?.Process(message)==true && IsHandleCreated && !IsDisposed)
        {
            _idleReceiverPoll?.Cancel();
            if(_windowsPower.Locked||_windowsPower.Asleep)_touchRun?.Cancel();
            _=ApplyWindowsPowerNotification();
        }
        base.WndProc(ref message);
        if(message.Msg is 0x001a or 0x031a)
        {
            WindowChrome.Apply(this);
            WindowChrome.ApplyDarkScrollbars(_receiverNavigation);
            WindowChrome.ApplyDarkScrollbars(_outputList);
            if(_settingsWindow is { IsDisposed:false })WindowChrome.Apply(_settingsWindow);
        }
    }

    bool HasActivePrivacyTarget() => _desiredConnection ||
        _pairedReceivers.Values.Any(client => client.TouchLeaseId != null || ReceiverSessionActive(client));

    bool ShouldMonitorPrivacyScreen() => !_cleanedUp && !IsDisposed &&
        StreamingPerformanceStore.ReadPrivacyScreenCover(_settingsFolder) &&
        (_windowsPower.PrivacyCovered || HasActivePrivacyTarget());

    void SyncPrivacyMonitorTimer()
    {
        _privacyTimer.Enabled = ShouldMonitorPrivacyScreen();
    }

    static string PrivacyCoverMessage => Text("检测到远控隐私屏，接收画面已自动遮蔽。", "Remote privacy screen detected. Remote video is hidden.");

    bool RefreshPrivacyCoverState(bool applyImmediately = true, bool forceProbe = false)
    {
        if (_cleanedUp || IsDisposed) return false;
        var enabled = StreamingPerformanceStore.ReadPrivacyScreenCover(_settingsFolder);
        // Gate on Suspended rather than Asleep so physical display-off does not uncover FollowWindows=false receivers.
        var active = enabled && !_windowsPower.Locked && !_windowsPower.Suspended &&
            (forceProbe || HasActivePrivacyTarget()) && RemotePrivacyDetector.DetectActive();
        if (!_windowsPower.SetPrivacyCovered(active)) return false;

        if (active) try { _touchRun?.Cancel(); } catch (ObjectDisposedException) { }
        try { _idleReceiverPoll?.Cancel(); } catch (ObjectDisposedException) { }
        if (applyImmediately && IsHandleCreated && !IsDisposed) _ = ApplyWindowsPowerNotification();
        if (_statusMessage != null) _status.Text = _statusMessage();
        return true;
    }

    // A locked receiver also refuses pairing and split setup. Probe before starting playback,
    // after those steps, and keep the requested routes for the unlock poll.
    async Task<bool> DeferPlaybackForPrivacy()
    {
        SyncPrivacyMonitorTimer();
        if (RefreshPrivacyCoverState(applyImmediately: false, forceProbe: true) || _windowsPower.PrivacyCovered)
            await ApplyWindowsPower(forcePrivacyProbe: true);
        return _windowsPower.PrivacyCovered;
    }

    async Task ApplyWindowsPowerNotification()
    {
        try { await ApplyWindowsPower(); }
        catch(ObjectDisposedException) { }
    }

    async Task ApplyWindowsPower(bool forcePrivacyProbe = false)
    {
        if(_cleanedUp||IsDisposed)return;
        try { await _powerSync.WaitAsync(); }
        catch(ObjectDisposedException){return;}
        try
        {
            if(_cleanedUp||IsDisposed)return;
            if(IsHandleCreated)_windowsPower.EnsureSessionNotification(Handle);
            RefreshPrivacyCoverState(applyImmediately: false, forceProbe: forcePrivacyProbe);
            var windowsAsleep=_windowsPower.Asleep;
            var wakeSequence=_windowsPower.WakeSequence;
            var unlockSequence=_windowsPower.UnlockSequence;
            var wokeUp=wakeSequence!=_handledWakeSequence;
            var unlocked=unlockSequence!=_handledUnlockSequence;
            if((wokeUp||unlocked)&&!_windowsPower.Covered&&!windowsAsleep)
            {
                _handledWakeSequence=wakeSequence;
                _handledUnlockSequence=unlockSequence;
                if(unlocked)_unlockGraceUntil=Environment.TickCount64+4_000;
                MultiDisplay.InvalidateTopologyCache();
                foreach(var controller in _outputControllers.Values)controller.ResetLockRecovery(refreshStreams:unlocked);
                _recovery.Reset();
                _resumeRetry.Clear();
                _wakePollPending=true;
            }
            var receivers=_pairedReceivers.ToArray();
            await Task.WhenAll(receivers.Select(async pair=>{
                var (address,client)=pair;
                if(client.TouchLeaseId is not { } lease ||
                    _receiverInfo.TryGetValue(address,out var info)&&!info.HostDisplayPower)return;
                bool followWindows;
                try { followWindows=_preferences.Read(client).FollowWindows; }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or ObjectDisposedException){return;}
                var state=_windowsPower.ReceiverState(followWindows);
                if(!_powerDelivery.Begin(address,lease,state,Environment.TickCount64))return;
                try { await SendReceiverPower(client,lease,state); }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException or ObjectDisposedException) { }
            }));
            ScheduleWakePoll();
        }
        finally { if(!_cleanedUp)try{_powerSync.Release();}catch(ObjectDisposedException){} }
    }

    void ScheduleWakePoll()
    {
        if(!_wakePollPending||_windowsPower.Covered||_windowsPower.Asleep||_busy||_waitingForAction||_desktopActionWaiting||
            _cleanedUp||!IsHandleCreated||IsDisposed)return;
        BeginInvoke(new Action(async()=>{
            if(!_wakePollPending||_windowsPower.Covered||_windowsPower.Asleep||_busy||_waitingForAction||_desktopActionWaiting||_cleanedUp||IsDisposed)return;
            _wakePollPending=false;
            await Act(PollConnected);
        }));
    }

    async Task<BoxStatus> SendReceiverPower(BoxClient client,string lease,HostDisplayState state)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var status=await client.HostDisplayPower(state,lease,deadline.Token);
        var address=client.Address.ToString();
        if(_pairedReceivers.GetValueOrDefault(address)==client&&client.TouchLeaseId==lease&&
            _windowsPower.ReceiverState(SafeReadPreferences(client).FollowWindows)==state)
            _powerDelivery.Confirm(address,lease,state,Environment.TickCount64,status);
        return status;
    }

    async Task<BoxStatus> RepairReceiverPower(BoxClient client,BoxStatus status)
    {
        if(status.HostDisplay is not ("off" or "locked" or "suspended"))return status;
        try { await _powerSync.WaitAsync(); }
        catch(ObjectDisposedException){return status;}
        try
        {
            if(_cleanedUp||_windowsPower.ReceiverState(SafeReadPreferences(client).FollowWindows)!=HostDisplayState.On||
                client.TouchLeaseId is not { } lease)return status;
            _powerDelivery.Forget(client.Address.ToString());
            return await SendReceiverPower(client,lease,HostDisplayState.On);
        }
        finally { if(!_cleanedUp)try{_powerSync.Release();}catch(ObjectDisposedException){} }
    }

    void ChangePreferences(Func<ReceiverPreferences,ReceiverPreferences> change,bool updateStartup=false)
    {
        if(_client is null)return;
        try
        {
            var next=change(_preferences.Read(_client));
            _preferences.Save(_client,next);

            if(updateStartup)SyncStartup();
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException)
        { SetStatus(()=>Text("无法保存接收端设置。", "Could not save receiver preferences.")); }
    }

    void SyncStartup()
    {
        if(!DesktopIntegration.IsProductionFolder(_settingsFolder))return;
        var executable = _desktopSession ? DesktopFrontendExecutable : Environment.ProcessPath;
        if (executable is null) return;
        var alwaysStart=DesktopIntegration.ReadStartupAlways(_settingsFolder);
        var enabled=alwaysStart||_pairedReceivers.Values.Any(client=>_preferences.Read(client).Resume);
        LaunchAtSignIn.Configure(enabled,executable,_desktopSession ? DesktopFrontendDll : null);
    }

    void UpdateOutputList()
    {
        var legacySingle=IsSingleLegacyOrMirrorMode();
        var prefCache=SnapshotPreferences();
        var allRows=CollectUnifiedRows(addressFilter:null,prefCache);
        var scopedRows=_receiverFilter is null
            ? allRows
            : allRows.Where(r=>StringComparer.Ordinal.Equals(r.Address,_receiverFilter)).ToList();
        var countAll=scopedRows.Count;
        var countConnected=scopedRows.Count(r=>r.Running);
        var countAvailable=scopedRows.Count(r=>r.Online&&!r.NeedsRepair&&!r.Busy&&!r.PlaybackBlocked&&r.Display is not null);
        var countAttention=scopedRows.Count(r=>!r.Online||r.NeedsRepair||r.Busy||r.PlaybackBlocked||r.ErrorText is not null);

        var filtered=_displayFilter switch
        {
            DisplayFilterMode.Connected=>scopedRows.Where(r=>r.Running).ToList(),
            DisplayFilterMode.Available=>scopedRows.Where(r=>r.Online&&!r.NeedsRepair&&!r.Busy&&!r.PlaybackBlocked&&r.Display is not null).ToList(),
            DisplayFilterMode.Attention=>scopedRows.Where(r=>!r.Online||r.NeedsRepair||r.Busy||r.PlaybackBlocked||r.ErrorText is not null).ToList(),
            _=>scopedRows
        };

        if(_displayFilterBar is not null)
        {
            var showUnifiedTools=!legacySingle&&_pairedReceivers.Count>0;
            _displayFilterBar.Visible=showUnifiedTools;
            _selectAvailableButton.Visible=showUnifiedTools;
            _clearSelectionButton.Visible=showUnifiedTools;
            _filterAllChip.Text=Text($"全部 ({countAll})",$"All ({countAll})");
            _filterConnectedChip.Text=Text($"已连接 ({countConnected})",$"Connected ({countConnected})");
            _filterAvailableChip.Text=Text($"在线可用 ({countAvailable})",$"Available ({countAvailable})");
            _filterAttentionChip.Text=Text($"异常/离线 ({countAttention})",$"Issues ({countAttention})");
            _filterAllChip.Selected=_displayFilter==DisplayFilterMode.All;
            _filterConnectedChip.Selected=_displayFilter==DisplayFilterMode.Connected;
            _filterAvailableChip.Selected=_displayFilter==DisplayFilterMode.Available;
            _filterAttentionChip.Selected=_displayFilter==DisplayFilterMode.Attention;
        }

        _outputList.Visible=!legacySingle&&filtered.Count>0;
        _unifiedTableHint.Visible=!legacySingle&&_pairedReceivers.Count>0;
        if(_legacyProfileLabel is not null)_legacyProfileLabel.Visible=_profiles.Visible=legacySingle&&_box is not null;
        _signIn.Visible=_followPower.Visible=!legacySingle&&_pairedReceivers.Count>0;

        if(_pairedReceivers.Count==0){UpdateDashboard(allRows,prefCache);return;}
        _renderingOutputs=true;
        try
        {
            // Unified toggle state reflects checked receivers (or all paired receivers if none checked).
            var prefTargets=_pairedReceivers.Values.Where(c=>{
                var p=SafeReadPreferences(c,prefCache);
                var s=_drafts.GetValueOrDefault(c.Fingerprint)??p.Selected??[];
                return s.Length>0;
            }).ToArray();
            if(prefTargets.Length==0)prefTargets=_pairedReceivers.Values.ToArray();
            _signIn.Checked=prefTargets.Length>0&&prefTargets.All(c=>SafeReadPreferences(c,prefCache).ResumeAtSignIn);
            _followPower.Checked=prefTargets.Length>0&&prefTargets.All(c=>SafeReadPreferences(c,prefCache).FollowWindows);
            if(_client is not null)_experimental.Checked=SafeReadPreferences(_client,prefCache).Experimental;

            var rowKeys=filtered.Select(r=>r.RowKey).ToArray();
            var existingKeys=_outputList.Rows.Cast<DataGridViewRow>()
                .Select(r=>(r.Tag as UnifiedRowTag)?.RowKey)
                .ToArray();
            var rowsRebuilt=!existingKeys.SequenceEqual(rowKeys);
            if(rowsRebuilt)
            {
                _outputList.SuspendLayout();
                _outputList.Rows.Clear();
                foreach(var _ in filtered)_outputList.Rows.Add();
                _outputList.ResumeLayout(false);
            }

            var highContrast=SystemInformation.HighContrast;
            for(var index=0;index<filtered.Count;index++)
            {
                var item=filtered[index];
                var row=_outputList.Rows[index];
                var nextTag=new UnifiedRowTag(item.Address,item.Fingerprint,item.Selection,item.RowKey,item.Checkable,item.ActionKind);
                if(!Equals(row.Tag,nextTag))row.Tag=nextTag;
                if(!Equals(row.Cells[0].Value,item.Checked))row.Cells[0].Value=item.Checked;
                if(row.Cells[0].ReadOnly!=!item.Checkable)row.Cells[0].ReadOnly=!item.Checkable;
                var receiverCell=$"{item.Address}\n{item.PlatformTag}";
                if(!Equals(row.Cells[1].Value,receiverCell))row.Cells[1].Value=receiverCell;
                var receiverTip=$"{item.Address} ({item.PlatformTag})";
                if(row.Cells[1].ToolTipText!=receiverTip)row.Cells[1].ToolTipText=receiverTip;
                if(!Equals(row.Cells[2].Value,item.DisplayLabel))row.Cells[2].Value=item.DisplayLabel;
                if(row.Cells[2].ToolTipText!=item.DisplayTooltip)row.Cells[2].ToolTipText=item.DisplayTooltip;
                if(!Equals(row.Cells[3].Value,item.OutputText))row.Cells[3].Value=item.OutputText;
                if(row.Cells[3].ToolTipText!=item.OutputTooltip)row.Cells[3].ToolTipText=item.OutputTooltip;
                if(!Equals(row.Cells[4].Value,item.StatusText))row.Cells[4].Value=item.StatusText;
                if(row.Cells[4].ToolTipText!=item.StatusText)row.Cells[4].ToolTipText=item.StatusText;
                if(!Equals(row.Cells[5].Value,item.ActionText))row.Cells[5].Value=item.ActionText;
                if(!highContrast)
                {
                    var backColor=item.Checked&&item.Online?Color.FromArgb(20,40,58):Color.FromArgb(16,30,50);
                    var selColor=Color.FromArgb(30,51,72);
                    var foreColor=item.Checkable||item.Running?ScreenBridgeTheme.Ink:ScreenBridgeTheme.Muted;
                    if(row.DefaultCellStyle.BackColor!=backColor)row.DefaultCellStyle.BackColor=backColor;
                    if(row.DefaultCellStyle.SelectionBackColor!=selColor)row.DefaultCellStyle.SelectionBackColor=selColor;
                    if(row.DefaultCellStyle.ForeColor!=foreColor)row.DefaultCellStyle.ForeColor=foreColor;
                    if(row.Cells[4].Style.ForeColor!=item.StatusColor)row.Cells[4].Style.ForeColor=item.StatusColor;
                }
            }
        }
        finally{_renderingOutputs=false;}
        if(!_desktopSession)_outputList.FitRows();
        UpdateDashboard(allRows,prefCache);
    }

    static Task OpenPage(string uri)
    {
        using var process=Process.Start(new ProcessStartInfo(uri){UseShellExecute=true});
        return Task.CompletedTask;
    }

    void UpdateHostStatus()
    {
        var virtualCount=WindowsDisplay.FindVirtualDisplays().Count;
        if(virtualCount>0)
        {
            _hostStatus.Text=Text($"{virtualCount} 块独立虚拟屏已就绪。", $"{virtualCount} independent virtual displays are ready.");
            return;
        }
        if(DriverSetup.DriverNotice(WindowsDisplay.DriverStatus()) is {} notice)
        {
            _hostStatus.Text=notice;
            return;
        }
        if(SetupPayload.Bundled&&_readiness is { } status)
        {
            _hostStatus.Text=status.Display is not null?Text("虚拟副屏已就绪。", "The virtual secondary display is ready."):
                status.DriverPresent?Text("已检测到驱动，连接时会尝试启用副屏。", "The driver is installed. Connect to activate the secondary display."):
                Text("复制主屏可直接使用。首次扩展时可点击「连接」授权安装驱动。", "Mirroring is available immediately. Select Connect to authorize driver installation when first extending.");
            return;
        }
        _hostStatus.Text=_readiness?.Describe()??Text("正在检查 Windows…", "Checking Windows…");
    }

    async Task PrepareWindows(string layout,bool installDriver=false,CancellationToken cancellation=default)
    {
        SetStatus(()=>UiLanguage.Text("正在检查 Windows 串流环境…", "Checking the Windows streaming setup…"));
        var extend=layout=="extend"&&!installDriver;
        if (installDriver) RequireDisplayIdle();
        if (SetupPayload.Bundled)
        {
            var selected = new List<DisplayInfo>();
            if (installDriver)
            {
                foreach (var (address, client) in _pairedReceivers)
                {
                    if (!_inventories.TryGetValue(address, out var status)) continue;
                    var preferences = SafeReadPreferences(client);
                    if (_drafts.TryGetValue(client.Fingerprint, out var draft)) preferences = preferences with { Selected = draft };
                    selected.AddRange(preferences.Eligible(status));
                }
                _gpuSummary = null;
            }
            await _setup.Prepare(extend, installDriver, cancellation, Math.Max(1, selected.Count), ExactVirtualModes(selected));
        }
        if(VideoPort==0)
            _readiness=await HostComponents.StartAndCheckAsync(ReceiverAddress(),extend);
        else
        {
            if(extend&&WindowsDisplay.Find() is null)WindowsDisplay.TryEnableSecondary();
            _readiness=await HostComponents.CheckAsync(ReceiverAddress(),ManagedCapture.VideoPort);
        }
        UpdateHostStatus();
        _screen=_readiness.Display;
        UpdateProfiles();
        if(VideoPort==0&&!_readiness.Sunshine)
        {
            SetStatus(()=>UiLanguage.Text("服务已请求启动，但串流端口仍未响应。请检查 Sunshine 日志。", "Sunshine received the start request, but its streaming port is still unavailable. Check the Sunshine log."));
            return;
        }
        if(extend&&_screen is null)
        {
            SetStatus(()=>UiLanguage.Text("Sunshine 已启动。Windows 识别到虚拟副屏后才能作为扩展屏使用。", "Sunshine has started. Windows must detect the virtual secondary display before it can be used as an extension."));
            return;
        }
        SetStatus(()=>VideoPort==0?UiLanguage.Text("Sunshine 已就绪。可以从本窗口发起连接。", "Sunshine is ready. Start the connection from this window."):
            UiLanguage.Text("发起连接时，窗口会自动启动串流组件。", "The streaming component starts automatically when you connect."));
    }

    async Task PairVideo(CancellationToken cancellation=default)
    {
        var client=Client;
        var info=await client.Info(cancellation);
        if(info.ExclusiveSession&&client.HasLease)
            throw new InvalidOperationException(Text("请先断开，再发起视频配对。","Disconnect before starting video pairing."));
        await WithReceiverLease(client,info,cancellation,()=>PairVideoCore(cancellation),retain:false,shared:false);
    }

    async Task PairVideoCore(CancellationToken cancellation=default)
    {
        await PrepareWindows(SelectedLayout,cancellation:cancellation);
        var port=VideoPort;
        if(port==0&&_readiness?.Sunshine!=true)return;
        if(port!=0)
        {
            var info=await RequireManagedReceiver();
            if((await Client.Status(cancellation)).StreamProfile is not null)
                throw new InvalidOperationException(UiLanguage.Text("请先暂停串流，再发起视频配对。", "Pause the stream before starting video pairing."));
            await _capture.EnsureStarted(SelectedLayout,ReceiverAddress());
            await Client.Presence("online",cancellation);
            await _capture.Pairing.Ensure(Client,Client.Address,info.DeviceId,cancellation);
            await Client.Stop(cancellation);
            SetStatus(()=>UiLanguage.Text("视频配对完成，可以发起连接。", "Video pairing is complete. You can connect now."));
            return;
        }
        await Client.Presence("online",cancellation);
        var pairing=await Client.VideoPair(port,cancellation);
        await OpenPage("https://localhost:47990/");
        MessageBox.Show(this,UiLanguage.Text($"在 Windows 的 Sunshine 网页打开 PIN 页面并输入 {pairing.VideoPin}。",$"Open the PIN page in Sunshine on Windows and enter {pairing.VideoPin}."),UiLanguage.Text("视频配对","Video pairing"),MessageBoxButtons.OK,MessageBoxIcon.Information);
    }

    void ClearLegacyConnection()
    {
        _desiredConnection = false;
        _legacyPlaybackPending = false;
        _legacyCaptureOwner = null;
    }

    Task Pause()=>Pause(releaseLease:true);

    async Task Pause(bool releaseLease)
    {
        var client=Client;
        var legacy=_desiredConnection;
        ClearLegacyConnection();
        _resumePending.Remove(client.Address.ToString());
        _powerDelivery.Forget(client.Address.ToString());
        ChangePreferences(p=>p with {ResumeRequested=false},updateStartup:true);
        try
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if(client.HasLease||_receiverInfo.GetValueOrDefault(client.Address.ToString())?.ExclusiveSession!=true)
                await client.Stop(deadline.Token);
            SetStatus(()=>Text("已断开，默认方案已保留。","Disconnected. Default plan kept."));
        }
        finally
        {
            if(legacy&&_desiredVideoPort!=0)_capture.Stop();
            if(legacy)ReleaseLegacyDisplay();
            _multi.Stop();
            if(releaseLease)await ReleaseReceiverLease(client);
            if(_box is not null)_box=_box with { Outputs=[], StreamProfile=null };
            if(_outputControllers.Values.Any(c=>c.Requested)||(_desiredConnection&&_desiredLayout=="extend"))
            {
                try { await ApplyUnifiedTopologyAsync(null,[],CancellationToken.None); }
                catch(InvalidOperationException) { }
            }
            UpdateOutputList();
            RefreshDisplayLayoutPageIfClean();
        }
    }

    bool ConfirmRemoveReceiver(string address)
    {
        IWin32Window owner = _settingsWindow is { Visible: true, IsDisposed: false } ? _settingsWindow : this;
        var confirm = MessageBox.Show(owner,
            Text($"确定要删除接收端 {address} 吗？\n\n将断开该接收端的扩展连接、撤销配对授权，并清理本机保存的显示器映射、偏好配置与未使用的虚拟副屏。",
                $"Remove receiver {address}?\n\nThis disconnects active outputs for this receiver, revokes pairing access, and cleans up saved display mappings, preferences, and unused virtual displays."),
            Text("删除接收端", "Remove receiver"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        return confirm == DialogResult.Yes;
    }

    async Task PromptRemoveReceiver(string address)
    {
        if (_userBusy || _connectCancellation is not null || !_pairedReceivers.ContainsKey(address)) return;
        if (!ConfirmRemoveReceiver(address)) return;
        await Act(() => RemoveReceiver(address, skipConfirmation: true), userAction: true);
    }

    async Task RemoveReceiver(string address, bool skipConfirmation = false, bool localOnly = false)
    {
        if (_connectCancellation is not null || !_pairedReceivers.TryGetValue(address, out var client)) return;
        if (!skipConfirmation && !ConfirmRemoveReceiver(address)) return;
        if (_touchOwner == client) StopDesktopTouch();
        if (_touchErrorOwner == client) { _touchErrorOwner=null; _touchError=null; }

        var isSelected = _client == client;
        var controller = _outputControllers.GetValueOrDefault(address);
        string? knownDeviceId = _inventories.GetValueOrDefault(address)?.DeviceId
            ?? _receiverInfo.GetValueOrDefault(address)?.DeviceId
            ?? _receiverDeviceIds.GetValueOrDefault(address);
        var remoteUnpaired = false;
        var hadLegacy = isSelected && _desiredConnection;

        if (hadLegacy)
        {
            ClearLegacyConnection();
            if (_capture.Available && _capture.Pairing.Configured && knownDeviceId is { Length: 32 } && _capture.Running)
            {
                try { await _capture.Pairing.Revoke(knownDeviceId); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException) { }
            }
            if (_desiredVideoPort != 0) _capture.Stop();
            ReleaseLegacyDisplay();
        }
        _resumePending.Remove(address);
        _powerDelivery.Forget(address);

        if (localOnly)
        {
            client.ClearLocalLease();
            controller?.Stop();
        }
        else try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (hadLegacy || controller?.Requested == true || client.HasLease || _receiverInfo.GetValueOrDefault(address)?.ExclusiveSession != true)
            {
                try { await client.Stop(deadline.Token); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException) { }
            }
            controller?.Stop();
            if (knownDeviceId is null)
            {
                try { knownDeviceId = (await client.Info(deadline.Token)).DeviceId; }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException) { }
            }
            await client.Unpair(deadline.Token);
            remoteUnpaired = true;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException)
        {
            controller?.Stop();
        }
        finally
        {
            controller?.Stop();
            if (client.HasLease) await ReleaseReceiverLease(client);
        }

        // Revoke device certificate from any LocalSystem CaptureService slots independently of remote timeout.
        if (knownDeviceId is { Length: 32 })
        {
            if (_capture.Available && _capture.Pairing.Configured && !_desiredConnection && _capture.Running)
            {
                try { await _capture.Pairing.Revoke(knownDeviceId); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException) { }
                _capture.Stop();
            }
            await CaptureService.TryRevokeDeviceAsync(knownDeviceId);
        }

        // Reclaim this receiver's bindings, including those saved before a restart.
        if (knownDeviceId is { Length: 32 })
        {
            _reservations.TrackPreviousBindings(MultiDisplay.ReadSavedBindings(_settingsFolder, knownDeviceId));
            _reservations.Release(knownDeviceId);
        }
        var anyOtherActive = _desiredConnection || _outputControllers.Any(pair => pair.Key != address && pair.Value.Requested);
        if (!anyOtherActive)
        {
            ReleaseLegacyDisplay();
        }
        _reservations.Trim();

        _preferences.Remove(client);
        _drafts.Remove(client.Fingerprint);
        _layoutStore.RemoveReceiver(knownDeviceId, client.Fingerprint);
        CleanupReceiverStorage(_settingsFolder, address, client.Fingerprint, knownDeviceId);
        ForgetReceiverAddress(address);

        if (isSelected)
            SelectReceiver(_pairedReceivers.Keys.Order(StringComparer.Ordinal).FirstOrDefault());
        if (anyOtherActive)
        {
            try { await ApplyUnifiedTopologyAsync(null, [], CancellationToken.None); }
            catch (InvalidOperationException) { }
        }
        UpdateProfiles();
        UpdateDashboard();
        RefreshDisplayLayoutPageIfClean();
        SyncStartup();
        SetStatus(() => !remoteUnpaired
            ? Text($"已清理 {address} 的本机配置与空闲虚拟屏，未确认接收端解除配对。", $"Cleared local settings and unused virtual displays for {address}. Remote unpairing is unconfirmed.")
            : _capture.Available
                ? Text($"已删除接收端 {address}，配对授权、本机配置与空闲虚拟屏均已清理。", $"Removed receiver {address} and cleaned up pairing, local settings, and unused virtual displays.")
                : Text($"已删除接收端 {address} 并清理本机配置。旧版 Sunshine 的视频授权可在其管理页中撤销。", $"Removed receiver {address} and cleaned up local settings. Revoke its video access in legacy Sunshine settings if needed."));
    }

    async Task<BoxInfo> RequireManagedReceiver()
    {
        var info=await Client.Info();
        if(!info.AlternateStreaming)
            throw new InvalidOperationException(UiLanguage.Text("请更新接收端以使用一键连接。", "Update the receiver to enable integrated display switching."));
        return info;
    }

    BoxClient Client=>_client??throw new InvalidOperationException(UiLanguage.Text("请先配对接收端。","Pair the receiver first."));
    async Task Act(Func<Task> action,bool userAction=false)
    {
        if(_busy)
        {
            if(!userAction||_waitingForAction)return;
            _waitingForAction=true;
            try { while(_busy&&!IsDisposed)await Task.Delay(100); }
            finally { _waitingForAction=false; }
            if(IsDisposed)return;
        }
        _busy=true;
        _userBusy=userAction;
        if(userAction)foreach(var button in _actionButtons)button.Enabled=false;
        if(userAction){_actionMessage=null;_actionStatus.Text="";if(_settingsWindow.Visible)_settingsStatus.Text="";}
        try{await action();}
        catch(Exception ex)
        {
            _actionMessage=()=>ex.Message;
            if(!IsDisposed)
            {
                _actionStatus.Text=_actionMessage();
                if(_settingsWindow.Visible&&userAction)_settingsStatus.Text=_actionStatus.Text;
            }
        }
        finally
        {
            ReleaseIdleDisplaySession();
            _busy=false;
            _userBusy=false;
            SyncPrivacyMonitorTimer();
            if(userAction&&!IsDisposed)
            {
                foreach(var button in _actionButtons)button.Enabled=true;
                try { UpdateDashboard(); }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { _actionStatus.Text=error.Message; }
            }
            ScheduleWakePoll();
        }
    }

    async Task<BoxStatus> ReadInventory(BoxClient client,CancellationToken cancellation,CancellationToken interrupted=default)
    {
        var address=client.Address.ToString();
        try
        {
            var info=_receiverInfo.GetValueOrDefault(address);
            var cached=info is not null;
            info??=await client.Info(cancellation);
            var status=await client.Status(cancellation);
            if(OlderConfiguration(status,_inventories.GetValueOrDefault(address)))status=_inventories[address];
            if(!status.Paired||!StringComparer.Ordinal.Equals(status.DeviceId,info.DeviceId))throw new BoxRequestException("AUTH_EXPIRED");
            if(info.Platform is "windows" or "android")
            {
                if(status.PlaybackSupported is { } supported)
                    info=info with { PlaybackSupported=supported, OutputStreaming=supported, AlternateStreaming=supported, ExactOutputModes=supported };
                else
                {
                    if(cached)
                    {
                        info=await client.Info(cancellation);
                        if(!StringComparer.Ordinal.Equals(status.DeviceId,info.DeviceId))throw new BoxRequestException("AUTH_EXPIRED");
                    }
                    status=status with {PlaybackSupported=info.PlaybackSupported};
                }
            }
            try
            {
                if(!_preferences.AdoptLegacy(client))
                    _actionStatus.Text=Text("旧方案文件损坏，已保留原文件。请重新选择显示器。","The old plan was damaged and has been retained. Select the displays again.");
                if(_unverifiedPlans.Remove(address)&&_launchHidden&&_preferences.Read(client).Resume)_resumePending.Add(address);
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                _actionStatus.Text=Text("暂时无法迁移旧方案，刷新后将重试。","The previous plan could not be migrated. Refresh to retry.");
            }
            _receiverInfo[address]=info;
            _inventories[address]=status;
            if(status.Config is not null)TrackReceiverConfiguration(client,status);
            if(info.DeviceId is {Length:32} deviceId&&_receiverDeviceIds.GetValueOrDefault(address)!=deviceId)
            {
                _receiverDeviceIds[address]=deviceId;
                try { SavePairing(PairedFolder(address),address,client.Fingerprint,client.PairingToken,deviceId); }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
            }
            _offlineReceivers.Remove(address);
            _repairReasons.Remove(address);
            return status;
        }
        catch(Exception error) when(!interrupted.IsCancellationRequested&&(error is HttpRequestException or OperationCanceledException or BoxRequestException))
        {
            if(BoxClient.IsIdentityMismatch(error))
            {
                _repairReasons[address]="IDENTITY_CHANGED";
                _offlineReceivers.Remove(address);
            }
            else if(error is BoxRequestException { Code: "AUTH_EXPIRED" })
            {
                _repairReasons[address]="AUTH_EXPIRED";
                _offlineReceivers.Remove(address);
            }
            else
            {
                _repairReasons.Remove(address);
                _offlineReceivers.Add(address);
            }
            throw;
        }
    }

    Task RefreshBox()=>RefreshBox(CancellationToken.None);

    async Task RefreshBox(CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var client=Client;
        try { _box=await ReadInventory(client,deadline.Token); }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) { throw; }
        catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException)
        {
            UpdateOutputList();
            throw new InvalidOperationException(
                BoxClient.IsIdentityMismatch(error)?Text("此 IP 的接收端证书已变化（可能已重装或更换设备），请点击「重新配对」。","The receiver identity at this IP changed (reinstalled or replaced). Select Re-pair."):
                error is BoxRequestException?error.Message:
                Text("接收端暂时无法连接，请检查网络后刷新。","Receiver is unavailable. Check the network and refresh."),error);
        }
        _outputCapability=_receiverInfo.TryGetValue(client.Address.ToString(),out var refreshedInfo)&&refreshedInfo.OutputStreaming;
        _screen=WindowsDisplay.Find();UpdateProfiles();UpdateOutputList();UpdateHostStatus();
        UpdatePowerOptions();
        var box=_box;var screen=_screen;
        var connectors=box.Displays is {Length:>0} ? string.Join(", ",box.Displays.Select(display=>display.Connector)) : box.Display.Connector;
        SetStatus(()=>UiLanguage.Text($"接收端：{State(box.State)}  屏幕：{connectors}\n",$"Receiver: {State(box.State)}  Displays: {connectors}\n")+
            (_windowsPower.PrivacyCovered&&!_windowsPower.Locked&&HasActivePrivacyTarget()?PrivacyCoverMessage+"\n":
                box.HostDisplay=="locked"&&_windowsPower.Locked?Text("Windows 已锁定，接收画面已隐藏。\n", "Windows is locked. Remote video is hidden.\n"):
                box.PowerState=="standby"?Text("接收端显示器待机。\n", "Receiver displays are in standby.\n"):
                box.HostDisplay is "off" or "suspended"?Text("接收端已响应 Windows 熄屏。\n", "The receiver followed Windows display-off.\n"):"")+
            (_multi.Requested?Text("扩展桌面 · 各屏独立连接", "Extended desktop · independent displays"):
                box.Display.Connector==""&&box.Displays?.Count(display=>display.Active)>1?Error("MULTI_DISPLAY_NEEDS_MAPPING"):
                SelectedLayout=="mirror"?UiLanguage.Text("复制 Windows 主屏。","Mirror the Windows primary display."):
                screen==null?_hostStatus.Text:UiLanguage.Text($"Windows 副屏：{screen.Name}",$"Windows secondary display: {screen.Name}"))+
            (box.LastError is {Length:>0} code ? "\n"+Error(code):""));
    }

    void UpdatePowerOptions()
    {
        _loadingIdle=true;
        try
        {
            var available=_box?.PowerState is "on" or "standby";
            if(_settingsPowerCard is not null)_settingsPowerCard.Visible=available;
            else if(_idleTimeout.Parent is { } row)row.Visible=available;
            _idleLabel.Text=UiLanguage.Text("闲置熄屏", "Screen standby");
            var entries=IdleOptions.Select(seconds=>seconds==0?UiLanguage.Text("保持亮屏","Never"):
                UiLanguage.Text($"{seconds/60} 分钟",$"{seconds/60} min")).ToArray();
            if(!_idleTimeout.Items.Cast<string>().SequenceEqual(entries))
            {
                _idleTimeout.Items.Clear();
                _idleTimeout.Items.AddRange(entries);
            }
            _idleTimeout.SelectedIndex=Array.IndexOf(IdleOptions,_box?.IdleSeconds??120);
        }
        finally{_loadingIdle=false;}
    }
    bool ReceiverOnline(string address) => !_offlineReceivers.Contains(address) && !_repairReasons.ContainsKey(address);

    bool OwnsOutput(string address, string connector) =>
        _outputControllers.GetValueOrDefault(address)?.HasRoute(connector) == true ||
        _desiredConnection && _client is not null && _pairedReceivers.GetValueOrDefault(address) == _client;

    internal static bool HasLiveTelemetry(BoxStatus? status, bool online, Func<string, bool> ownsOutput) =>
        online && status is { Usage: null or "owned", Outputs: {} outputs } &&
        outputs.Any(output => output is { Occupied: false, State: "streaming" or "rendering_unverified", Stats: not null }
            && ownsOutput(output.Connector));

    async Task Poll()
    {
        var nextInterval = 2000;
        try
        {
            ApplyPendingDesktopFocus();
            if (_desktopRefreshPending && !_windowsPower.Locked && !_windowsPower.Asleep)
            {
                await RefreshDesktopInventoryAsync(_configurationLifetime.Token);
                return;
            }
            await PollConnected();
            if (!_desktopActionWaiting && !_wakePollPending && !_windowsPower.Locked && !_windowsPower.Asleep)
                await PollIdleReceivers();
            if (_windowsPower.Locked || _windowsPower.Asleep) return;
            // Legacy playback may have a newer status than the inventory cache.
            bool Live(string address, BoxStatus? status) => HasLiveTelemetry(status, ReceiverOnline(address), connector => OwnsOutput(address, connector));
            var legacy = _desiredConnection ? _client?.Address.ToString() : null;
            if ((legacy is not null && Live(legacy, _box)) ||
                _inventories.Any(pair => pair.Key != legacy && Live(pair.Key, pair.Value)))
                nextInterval = 1000;
        }
        finally
        {
            if (!_cleanedUp && _timer.Interval != nextInterval) _timer.Interval = nextInterval;
        }
    }

    async Task PollConnected()
    {
        SyncPrivacyMonitorTimer();
        await ApplyWindowsPower();
        // Keep leases and display routes intact while the receiver cannot start playback.
        if(_windowsPower.Covered)return;
        if(_pendingLayoutApply&&!_windowsPower.Asleep)
        {
            try { await ApplyUnifiedTopologyAsync(null,[],CancellationToken.None); }
            catch(InvalidOperationException) when(_windowsPower.Locked||Environment.TickCount64<_unlockGraceUntil) { }
            catch(InvalidOperationException) { _pendingLayoutApply=false; }
        }
        await RestoreConnections();
        var activeNonPrimary=_outputControllers
            .Where(entry=>entry.Value.Requested&&entry.Key!=_client?.Address.ToString())
            .Select(entry=>(Address:entry.Key,Controller:entry.Value,Client:_pairedReceivers[entry.Key]))
            .Where(item=>_windowsPower.ReceiverState(SafeReadPreferences(item.Client).FollowWindows)==HostDisplayState.On)
            .ToArray();
        if(activeNonPrimary.Length>0&&!_windowsPower.Locked)
        {
            var probeResults=await Task.WhenAll(activeNonPrimary.Select(async item=>{
                try
                {
                    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var status=await ReadInventory(item.Client,deadline.Token);
                    return (item.Address,item.Controller,item.Client,Status:(BoxStatus?)status,Unavailable:false);
                }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException)
                {
                    return (item.Address,item.Controller,item.Client,Status:(BoxStatus?)null,Unavailable:true);
                }
            }));
            foreach(var probe in probeResults)
            {
                if(_windowsPower.Locked)return;
                if(probe.Unavailable||probe.Status is null)
                {
                    await HandleUnavailable(probe.Client,probe.Controller);
                    continue;
                }
                try
                {
                    var status=probe.Status;
                    if(ReceiverLeaseLost(probe.Client,status))
                    {
                        await HandleReceiverLeaseLost(probe.Client,probe.Controller,status);
                        continue;
                    }
                    if(_windowsPower.ReceiverState(SafeReadPreferences(probe.Client).FollowWindows)!=HostDisplayState.On)continue;
                    status=await RepairReceiverPower(probe.Client,status);
                    if(_windowsPower.ReceiverState(SafeReadPreferences(probe.Client).FollowWindows)!=HostDisplayState.On)continue;
                    await probe.Controller.Poll(probe.Client,status,()=>_windowsPower.ReceiverState(SafeReadPreferences(probe.Client).FollowWindows)==HostDisplayState.On,handledChanges:_handledLayoutChanges);
                }
                catch(InvalidOperationException) when(_windowsPower.Locked||Environment.TickCount64<_unlockGraceUntil) { }
                catch(InvalidOperationException)
                {
                    await ReleaseReceiverLease(probe.Client);
                    UpdateOutputList();
                    throw;
                }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException) { await HandleUnavailable(probe.Client,probe.Controller); }
            }
        }
        if(_client is null||_windowsPower.Locked)
        {
            if(!_windowsPower.Locked)UpdateOutputList();
            return;
        }
        if(_windowsPower.ReceiverState(SafeReadPreferences(Client).FollowWindows)!=HostDisplayState.On)return;
        try { await RefreshBox(); }
        catch(InvalidOperationException error) when(error.InnerException is HttpRequestException or OperationCanceledException or BoxRequestException)
        {
            if(!_windowsPower.Asleep&&!_windowsPower.Locked)await HandleUnavailable(Client,_multi);
            throw;
        }
        if(_windowsPower.Locked)return;
        if(_box is not null&&(_multi.Requested||_desiredConnection)&&ReceiverLeaseLost(Client,_box))
        {
            await HandleReceiverLeaseLost(Client,_multi,_box);
            if(_desiredConnection)
            {
                ClearLegacyConnection();
                _capture.Stop();
                ReleaseLegacyDisplay();
            }
            UpdateOutputList();
            var resuming=_resumePending.Contains(Client.Address.ToString());
            SetStatus(()=>resuming
                ? UiLanguage.Text("会话已过期，正在自动重新连接…","Session expired. Reconnecting automatically…")
                : Error(_box?.Usage=="busy"?"RECEIVER_IN_USE":"SESSION_EXPIRED"));
            return;
        }
        if(_multi.Requested&&_box is not null)
        {
            if(_windowsPower.ReceiverState(SafeReadPreferences(Client).FollowWindows)!=HostDisplayState.On)return;
            try { _box=await RepairReceiverPower(Client,_box); }
            catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException) { return; }
            if(_windowsPower.ReceiverState(SafeReadPreferences(Client).FollowWindows)!=HostDisplayState.On)return;
            var client=Client;
            try { await _multi.Poll(client,_box,()=>_windowsPower.ReceiverState(SafeReadPreferences(client).FollowWindows)==HostDisplayState.On,
                Visible?ConfigureVirtualDisplays:null,_handledLayoutChanges); }
            catch(InvalidOperationException) when(_windowsPower.Locked||Environment.TickCount64<_unlockGraceUntil) { return; }
            catch(InvalidOperationException)
            {
                await ReleaseReceiverLease(client);
                UpdateOutputList();
                throw;
            }
            UpdateOutputList();UpdateDpi();RefreshDisplayLayoutPageIfClean();
            return;
        }
        if(!_desiredConnection||_desiredProfile==null||_box==null||_desiredLayout==null)return;
        if(_windowsPower.ReceiverState(SafeReadPreferences(Client).FollowWindows)!=HostDisplayState.On)return;
        try
        {
            VerifyLayout(_desiredLayout,_desiredVideoPort);
        }
        catch(InvalidOperationException)
        {
            if(_windowsPower.Locked||Environment.TickCount64<_unlockGraceUntil)return;
            ClearLegacyConnection();
            if(_desiredVideoPort!=0)_capture.Stop();
            await Client.Stop();
            await ReleaseReceiverLease(Client);
            throw;
        }
        if((!_legacyPlaybackPending&&!_recovery.ShouldRetry(_box,Environment.TickCount64))||!ModesFor(_desiredLayout).Contains(_desiredProfile))return;
        _recovery.RecordAttempt(Environment.TickCount64);
        SetStatus(()=>UiLanguage.Text("正在重新连接接收端…", "Reconnecting to receiver…"));
        if(_desiredLayout=="extend")WindowsDisplay.Apply(_screen!,_desiredProfile);
        if(_desiredVideoPort!=0)await _capture.EnsureStarted(_desiredLayout,ReceiverAddress());
        var cancellation = _configurationLifetime.Token;
        var retryClient = Client;
        await retryClient.Presence("online", cancellation);
        var overlay = StreamingPerformanceStore.ReadOverlay(_settingsFolder);
        var info = overlay ? await retryClient.Info(cancellation) : null;
        if(await DeferPlaybackForPrivacy()){_legacyPlaybackPending=true;return;}
        await retryClient.Apply(_box.DisplayGeneration, _desiredProfile, _desiredLayout, _desiredVideoPort, cancellation, overlay, info);
        _legacyPlaybackPending=false;
        _legacyCaptureOwner = _desiredVideoPort != 0 ? retryClient : null;
    }

    async Task PollIdleReceivers()
    {
        // An idle or offline receiver should not hold up recovery of the displays in use.
        var idleReceivers=_pairedReceivers.Where(pair=>!_outputControllers[pair.Key].Requested&&pair.Key!=_client?.Address.ToString()).ToArray();
        if(idleReceivers.Length==0)return;
        using var idlePoll=new CancellationTokenSource();
        _idleReceiverPoll=idlePoll;
        var probeNow=Environment.TickCount64;
        try
        {
            await Task.WhenAll(idleReceivers.Select(async pair=>{
                var (addr,idleClient)=pair;
                var backoff=_offlineReceivers.Contains(addr)||_repairReasons.ContainsKey(addr)?8_000:4_000;
                if(probeNow-_lastReceiverProbe.GetValueOrDefault(addr)<backoff)return;
                _lastReceiverProbe[addr]=probeNow;
                try
                {
                    using var idleDeadline=CancellationTokenSource.CreateLinkedTokenSource(idlePoll.Token);
                    idleDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                    await ReadInventory(idleClient,idleDeadline.Token,idlePoll.Token);
                }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException) { }
            }));
        }
        finally {_idleReceiverPoll=null;}
        if(!_cleanedUp&&!IsDisposed&&!_windowsPower.Locked)UpdateOutputList();
    }

    async Task HandleUnavailable(BoxClient client,MultiDisplay controller)
    {
        var address=client.Address.ToString();
        var requested=controller.Requested;
        if(_repairReasons.ContainsKey(address))controller.Stop();
        else controller.Unreachable();
        if(requested&&!controller.Requested)
        {
            if(!_repairReasons.ContainsKey(address)&&_preferences.Read(client).ResumeRequested)_resumePending.Add(address);
            await ReleaseReceiverLease(client);
        }
    }

    async Task HandleReceiverLeaseLost(BoxClient client,MultiDisplay controller,BoxStatus status)
    {
        var requested=controller.Requested;
        controller.Stop();
        _powerDelivery.Forget(client.Address.ToString());
        if(requested&&status.Usage!="busy"&&_preferences.Read(client).ResumeRequested)
            _resumePending.Add(client.Address.ToString());
        await ReleaseReceiverLease(client);
    }

    async Task RestoreConnections()
    {
        if(_windowsPower.Asleep||_windowsPower.Locked)return;
        foreach(var address in _resumePending.Concat(_unverifiedPlans).Distinct(StringComparer.Ordinal).ToArray())
        {
            if(_resumeRetry.GetValueOrDefault(address)>Environment.TickCount64)continue;
            var retryInterval=Environment.TickCount64<_unlockGraceUntil+26_000 ? 3_000 : 12_000;
            _resumeRetry[address]=Environment.TickCount64+retryInterval;
            var client=_pairedReceivers[address];
            try
            {
                using var probeDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var status=await ReadInventory(client,probeDeadline.Token);
                _unverifiedPlans.Remove(address);
                if(_pendingRotations.TryGetValue(client,out var pendingRot))
                {
                    if(status.Config?.Rotating is not null)continue;
                    if(VerifiedRotationConfirmed(pendingRot.Before,pendingRot.Display,pendingRot.TargetAngle,status) &&
                       SplitParents(status).SingleOrDefault(d=>d.Connector==pendingRot.Display.Connector &&
                           StringComparer.OrdinalIgnoreCase.Equals(d.EdidSha256??"",pendingRot.Display.EdidSha256??"")) is {} rotPanel)
                    {
                        var delta=rotPanel.Rotation-pendingRot.Display.Rotation;
                        var diskPrefs=_preferences.Read(client);
                        var rotatedDisk=RotateActiveLayout(diskPrefs,rotPanel,delta);
                        if(rotatedDisk!=diskPrefs)_preferences.Save(client,rotatedDisk);
                        if(pendingRot.Resume is {} prevRun)_pendingRotationResumes[address]=RotateActiveLayout(prevRun,rotPanel,delta);
                    }
                    _pendingRotations.Remove(client);
                }
                var hasRotationResume=_pendingRotationResumes.TryGetValue(address,out var rotationResume);
                var preferences=hasRotationResume?rotationResume!:_preferences.Read(client);
                if(!_resumePending.Contains(address)||(!hasRotationResume && !preferences.ResumeRequested)){_resumePending.Remove(address);_pendingRotationResumes.Remove(address);continue;}
                if(_releasedRegions.TryGetValue(address,out var released) && preferences.Selected is {} selection)
                    preferences=preferences with {Selected=selection.Where(item=>item.RegionId is null||!released.Contains(item.RegionId)).ToArray()};
                var eligible=preferences.Eligible(status);
                if(eligible.Length==0){if(status.UsesPublishedLayout){_resumePending.Remove(address);_pendingRotationResumes.Remove(address);}continue;}
                if(status.UsesPublishedLayout)preferences=preferences with {Selected=eligible.Select(OutputSelection.From).ToArray(),UseSplit=false,ActiveSplitPlan=null};
                var capability=_receiverInfo[address];
                if(status.PlaybackSupported==false||!capability.OutputStreaming){_resumePending.Remove(address);_pendingRotationResumes.Remove(address);continue;}
                using var connectDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(18));
                await WithReceiverLease(client,capability,connectDeadline.Token,
                    ()=>ConnectOutputs(client,status,preferences,capability.ExactOutputModes,connectDeadline.Token),shared:UseSharedLease(capability,status));
                _resumePending.Remove(address);
                _pendingRotationResumes.Remove(address);
            }
            catch(BoxRequestException error) when(error.Code=="RECEIVER_IN_USE")
            {
                _resumePending.Remove(address);
                _pendingRotationResumes.Remove(address);
                if(client==_client)SetStatus(()=>Error("RECEIVER_IN_USE"));
            }
            catch(Exception error) when(BoxClient.IsIdentityMismatch(error)||error is BoxRequestException { Code: "AUTH_EXPIRED" })
            {
                _resumePending.Remove(address);
                _pendingRotationResumes.Remove(address);
                _unverifiedPlans.Remove(address);
                UpdateDashboard();
            }
            catch(Exception error) when(error is InvalidOperationException or HttpRequestException or OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
            {
                if(client==_client)SetStatus(()=>Text("正在等待恢复已选扩展屏。", "Waiting to reconnect selected displays."));
            }
        }
    }
    Profile[] ModesFor(string layout)
    {
        if(_box is null)return [];
        if(layout=="extend")return _screen is null?[]:Profiles.Available(_box.Display,WindowsDisplay.Modes(_screen),_experimental.Checked);
        return Profiles.Available(_box.Display,[new Mode(1920,1080,60)],false);
    }
    Profile? ManualProfile=>_profiles.SelectedIndex>0&&_profiles.SelectedIndex<=_choices.Length?_choices[_profiles.SelectedIndex-1]:null;
    void UpdateProfiles()
    {
        var chosen=ManualProfile;
        _choices=ModesFor(SelectedLayout);
        _profiles.Items.Clear();
        _profiles.Items.Add(Text("自动匹配", "Auto match"));
        foreach(var p in _choices)_profiles.Items.Add($"{p.Width} × {p.Height} @ {p.Fps} Hz  ({p.BitrateKbps/1000} Mbps)");
        _profiles.SelectedIndex=chosen is null?0:Array.IndexOf(_choices,chosen)+1;
        _profiles.Enabled=!_multi.Requested;
        UpdateDpi();
    }
    void UpdateDpi()
    {
        _dpi.Visible=!_outputList.Visible;
        if(!_dpi.Visible)return;
        if(_box?.Displays is {Length:>0} displays&&(_multi.Requested||displays.Length>1&&_box.Display.Connector==""))
        {
            _dpi.AutoSize=true;
            _dpi.MaximumSize=new Size(490,0);
            _dpi.Text=string.Join("\n",displays.Select(display =>
            {
                var remote=_box.Outputs?.FirstOrDefault(output=>output.Connector==display.Connector);
                var message=_multi.Errors.GetValueOrDefault(display.Connector) ?? (remote?.LastError is { } code?Error(code):null);
                if(message is not null)return $"{display.Connector} · {message}";
                if(remote?.StreamProfile is { } route)
                    return $"{DescribeDisplay(display,route)} · {State(remote.State)}";
                return DescribeDisplay(display);
            }));
            return;
        }
        _dpi.AutoSize=false;
        _dpi.Height=43;
        var profile=ManualProfile??_choices.FirstOrDefault();
        if(_box is not null&&profile is not null)
        {
            var scaling=Profiles.RecommendDpi(_box.Display,profile);
            _dpi.Text=scaling is null
                ? UiLanguage.Text("显示器未报告可靠物理尺寸，缩放请在 Windows 设置中选。","The screen did not report a reliable size. Choose scaling in Windows Settings.")
                : UiLanguage.Text($"推荐 DPI 缩放 {scaling}%。可在 Windows 显示设置中调整。",$"Recommended scaling: {scaling}%. Adjust it in Windows display settings.");
        }
        else _dpi.Text=UiLanguage.Text("等待双端显示模式。","Waiting for compatible display modes.");
    }

    static string DescribeDisplay(DisplayInfo display,Profile? profile=null)
    {
        var mode=display.Preferred??display.Current;
        var scaling=Profiles.RecommendDpi(display,profile??new Profile(mode.Width,mode.Height,(int)Math.Round(mode.Rate),0));
        var dpi=scaling is null?UiLanguage.Text("缩放待手动设置","manual scaling"):UiLanguage.Text($"建议缩放 {scaling}%",$"{scaling}% scaling suggested");
        return $"{display.Connector} · {profile?.Width??mode.Width} × {profile?.Height??mode.Height} @ {(profile?.Fps??mode.Rate):0.##} Hz · {dpi}";
    }
    async Task ConnectFromTray()
    {
        if(_connectCancellation is null)await RunConnect(useDraft:false);
    }

    async Task Connect(CancellationToken cancellation,bool useDraft,bool allowElevation,bool confirmElevation)
    {
        var client=Client;
        SetStatus(()=>Text("正在检查接收端和显示器…","Checking the receiver and its displays…"));
        var initial=await ReadInventory(client,cancellation);
        if(initial.Usage=="busy")throw new BoxRequestException("RECEIVER_IN_USE");
        if(initial.PlaybackSupported==false)throw new InvalidOperationException(PlaybackExplanation(initial));
        var info=_receiverInfo[client.Address.ToString()];
        Task Start() => ConnectPrepared(client,initial,info,cancellation,useDraft);
        if(allowElevation && SelectedLayout=="extend")
        {
            if(VideoPort!=0 && info.AlternateStreaming && info.OutputStreaming)
            {
                var prefs=_preferences.Read(client);
                if(useDraft && _drafts.TryGetValue(client.Fingerprint,out var draft))prefs=prefs with {Selected=draft};
                if(prefs.Selected is {Length:>0})
                {
                    await ConnectWithPreparation(client,initial,info,prefs,confirmElevation,cancellation,Start);
                    return;
                }
            }
            else if(VideoPort==0 || info.AlternateStreaming)
            {
                var before=WindowsDisplay.FindVirtualDisplays(false).Select(d=>d.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                using var allocation=_reservations.DeferCleanup();
                try
                {
                    await PrepareConnectDisplays(1,[],PreferredMonitorPathsFor(initial.DeviceId),allowElevation:true,confirmElevation,cancellation);
                    await WithReceiverLease(client,info,cancellation,Start,shared:false);
                }
                finally
                {
                    // Legacy displays are owned by ReleaseLegacyDisplay, not by the multi-output allocator.
                    if (_legacyDisplay != null) before.Add(_legacyDisplay);
                    _reservations.TrackEnabled(before);
                }
                return;
            }
        }
        var shared=SelectedLayout=="extend"&&VideoPort!=0&&info.AlternateStreaming&&info.OutputStreaming&&UseSharedLease(info,initial);
        await WithReceiverLease(client,info,cancellation,Start,shared:shared);
    }

    bool ReceiverLeaseLost(BoxClient client,BoxStatus status)=>
        status.Usage is not null&&(!client.HasLease||status.Usage!="owned");

    async Task WithReceiverLease(BoxClient client,BoxInfo info,CancellationToken cancellation,Func<Task> action,bool retain=true,bool? shared=null)
    {
        if(_cleanedUp)return;
        _displaySession ??= DisplayMaintenance.EnterSession();
        if(!info.ExclusiveSession){await action();return;}
        var acquired=false;
        var hadLease=client.HasLease;
        var originalClaims=client.CurrentClaims();
        var success=false;
        try
        {
            var useShared = shared ?? (SelectedLayout == "extend" && VideoPort != 0 && info.OutputStreaming && (info.PerOutputSharing || _inventories.GetValueOrDefault(client.Address.ToString())?.UsesPublishedLayout==true));
            await client.AcquireLease(cancellation, shared: useShared);
            acquired=true;
            cancellation.ThrowIfCancellationRequested();
            await action();
            success=true;
        }
        finally
        {
            var active=_outputControllers.GetValueOrDefault(client.Address.ToString())?.Requested==true||client==_client&&_desiredConnection;
            if(acquired&&hadLease&&!success&&active)
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try{await client.ReleaseUnusedRegions(originalClaims,cleanup.Token);}
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException){}
            }
            if(acquired&&(!retain||!hadLease&&!success||!active))await ReleaseReceiverLease(client);
            SyncPrivacyMonitorTimer();
        }
    }

    static async Task ReleaseReceiverLease(BoxClient client,TimeSpan? limit=null)
    {
        using var timeout=new CancellationTokenSource(limit??TimeSpan.FromSeconds(3));
        try { await client.ReleaseLease(timeout.Token).ConfigureAwait(false); }
        catch(Exception error) when(error is OperationCanceledException or HttpRequestException or InvalidOperationException or IOException or JsonException) { }
    }

    async Task ConnectPrepared(BoxClient client,BoxStatus initial,BoxInfo info,CancellationToken cancellation,bool useDraft)
    {
        var layout=SelectedLayout;
        var preferred=ManualProfile;
        BoxInfo? capability=null;
        if(layout=="extend"&&VideoPort!=0)
        {
            capability=info.AlternateStreaming?info:throw new InvalidOperationException(Text("请更新接收端以使用一键连接。","Update the receiver to enable integrated display switching."));
            if(capability.OutputStreaming)
            {
                var prefs=_preferences.Read(client);
                var draft=useDraft?_drafts.GetValueOrDefault(client.Fingerprint):null;
                if(draft is not null)prefs=prefs with {Selected=draft};
                if(prefs.Selected is not {Length:>0})
                {
                    if(_multi.Requested&&prefs.Selected is [])
                    {
                        await Pause();
                        if(draft is not null)SaveAllDrafts();
                        return;
                    }
                    throw new InvalidOperationException(Text("请至少勾选一块已接入的显示器。", "Select at least one connected display."));
                }
                await ConnectOutputs(client,initial,prefs,capability.ExactOutputModes,cancellation);
                ClearLegacyConnection();
                if(draft is not null)SaveAllDrafts();
                ChangePreferences(p=>p with {ResumeRequested=true},updateStartup:true);
                _resumePending.Remove(client.Address.ToString());
                SetStatus(()=>Text("正在等待接收端画面。","Waiting for the receiver picture."));
                await RefreshBox();
                return;
            }
        }
        if(_multi.Requested)await Pause(releaseLease:false);
        if(layout=="extend"&&_outputControllers.Values.Any(controller=>controller.Requested))
            throw new InvalidOperationException(Text("此接收端需要升级后，才能与其他接收端同时扩展。", "Update this receiver to extend alongside other receivers."));
        if(_desiredConnection&&_desiredLayout!=layout)
        {
            ClearLegacyConnection();
            await client.Stop(cancellation);
        }
        await PrepareWindows(layout, cancellation: cancellation);
        cancellation.ThrowIfCancellationRequested();
        var port=VideoPort;
        if(port==0&&_readiness?.Sunshine!=true)return;
        await RefreshBox(cancellation);
        if(_box?.PowerState=="standby")
        {
            await client.WakeDisplay(cancellation);
            await RefreshBox(cancellation);
        }
        if(_box?.Display.Connector==""&&_box.Displays?.Count(display=>display.Active)>1)
            throw new BoxRequestException("MULTI_DISPLAY_NEEDS_MAPPING");
        VerifyLayout(layout,port);
        var overlay=StreamingPerformanceStore.ReadOverlay(_settingsFolder);
        var applyInfo=overlay || (port!=0 && capability is null) ? await client.Info(cancellation) : info;
        if (port!=0 && !applyInfo.AlternateStreaming)
            throw new InvalidOperationException(Text("请更新接收端以使用一键连接。", "Update the receiver to enable integrated display switching."));
        var receiver=port!=0?applyInfo:null;
        var modes=ModesFor(layout);
        var selected=preferred??modes.FirstOrDefault();
        if(_box==null||selected==null||!modes.Contains(selected))throw new InvalidOperationException(UiLanguage.Text("所选档位目前无法在双端使用。","The selected mode is no longer available on both displays."));
        ClearLegacyConnection();
        if(_box.StreamProfile is not null&&(_box.Layout!=layout||_box.StreamProfile!=selected.ForReceiver(applyInfo,overlay)||port!=0&&!_capture.IsReady(layout)))await client.Stop(cancellation);
        try
        {
            if(layout=="extend")
            {
                WindowsDisplay.Apply(_screen!,selected);
                _legacyDisplay=_screen?.MonitorId;
                _desiredProfile=selected;
                _desiredLayout=layout;
                _desiredConnection=true;
                if(_layoutStore.AutoRestore&&!_windowsPower.Locked)
                {
                    try { await ApplyUnifiedTopologyAsync(null,[],cancellation); }
                    catch(InvalidOperationException) { }
                }
                ClearLegacyConnection();
            }
            if(receiver is not null)await _capture.EnsureStarted(layout,client.Address,cancellation);
            await client.Presence("online",cancellation);
            if(receiver is not null)await _capture.Pairing.Ensure(client,client.Address,receiver.DeviceId,cancellation);
            _box=await client.Status(cancellation);
            _legacyPlaybackPending=await DeferPlaybackForPrivacy();
            if(!_legacyPlaybackPending)await client.Apply(_box.DisplayGeneration,selected,layout,port,cancellation,overlay,applyInfo);
        }
        catch
        {
            if(port!=0)_capture.Stop();
            ReleaseLegacyDisplay();
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await client.Stop(cleanup.Token); }
            catch(Exception error) when(error is OperationCanceledException or HttpRequestException or BoxRequestException or IOException) { }
            throw;
        }
        _recovery.Reset();
        _legacyCaptureOwner = port != 0 ? client : null;
        _desiredProfile=selected;_desiredLayout=layout;_desiredVideoPort=port;_desiredConnection=true;SyncPrivacyMonitorTimer();await RefreshBox();
    }

    readonly SemaphoreSlim _virtualDisplaySetupLock=new(1,1);

    // Already inside a session. This includes sign-in, wake, update and layout recovery.
    async Task ConnectOutputs(BoxClient client,BoxStatus initial,ReceiverPreferences preferences,bool exact,CancellationToken cancellation=default,bool skipTrim=false)
    {
        var selected=preferences.Eligible(initial);
        var local=selected.Length;
        if(local==0)throw new InvalidOperationException(Text("请至少勾选一块已接入的显示器。", "Select at least one connected display."));
        var controller=_outputControllers[client.Address.ToString()];
        var needed=_reservations.Required(initial.DeviceId,local);
        var preferredPaths=PreferredMonitorPathsFor(initial.DeviceId);
        var existing=WindowsDisplay.FindVirtualDisplays(false).Select(display=>display.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var allocation = _reservations.DeferCleanup();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            await client.ClaimRegions(initial,selected,cancellation);
            if(SetupPayload.Bundled)await _setup.EnsureCapture();
            cancellation.ThrowIfCancellationRequested();
            await _virtualDisplaySetupLock.WaitAsync(cancellation);
            try
            {
                await PrepareConnectDisplays(needed,[],preferredPaths,allowElevation:false,confirmElevation:false,cancellation);
                _reservations.TrackEnabled(existing);
            }
            finally { _virtualDisplaySetupLock.Release(); }
            if(initial.StreamProfile is not null||initial.Layout!="outputs"&&initial.State=="video_pairing")
            {
                await client.Stop(cancellation);
                if(client==_client)_capture.Stop();
            }
            await client.Presence("online",cancellation);
            if(initial.PowerState=="standby"||initial.HostDisplay=="off")await client.WakeDisplay(cancellation);
            var ready=await client.Status(cancellation);
            VerifySelectedRegions(initial,ready,preferences);
            var split=preferences.RequestedSplit(initial);
            if(split is not null && preferences.RequestedSplit(ready) is null)throw new BoxRequestException("DISPLAY_CHANGED");
            var requiresRegionMode=split is not null || preferences.Eligible(ready).Any(item=>item.RegionId!=null);
            exact|=requiresRegionMode;
            if(exact) RequirePreparedModes(ExactVirtualModes(preferences.Eligible(ready)));
            if(requiresRegionMode)
            {
                var outputs=preferences.Eligible(ready);
                var exactProfiles=outputs.Select(DisplayLayoutPlan.ExactProfile).OfType<Profile>().ToArray();
                var available=WindowsDisplay.FindVirtualDisplays(useCache:false).Select(WindowsDisplay.Modes).ToArray();
                if(outputs.Length==0||exactProfiles.Length!=outputs.Length)throw new BoxRequestException("MODE_UNSUPPORTED");
                var candidates=exactProfiles.Select(profile=>Enumerable.Range(0,available.Length)
                    .Where(index=>available[index].Any(mode=>Profiles.Supports(mode,profile))).ToArray()).ToArray();
                if(available.Length<needed||candidates.Any(matches=>matches.Length==0)||
                    candidates.SelectMany(matches=>matches).Distinct().Count()<outputs.Length)
                    throw new InvalidOperationException(Text("Windows 虚拟屏尚未提供所选分区的准确分辨率和刷新率。", "The Windows virtual displays do not yet offer the exact size and refresh rate of the selected regions."));
            }
            if(!ready.UsesPublishedLayout&&ready.SplitPlayback&&(split is not null||ready.SplitDisplays is {Length:>0}))
            {
                ready=await client.ApplySplit(ready.DisplayGeneration,split,cancellation);
                if(!preferences.MatchesAppliedSplit(ready))throw new BoxRequestException("DISPLAY_CHANGED");
            }
            SetStatus(()=>Text("正在启动所选显示器的串流。","Starting streams for the selected displays."));
            var receiverInfo=_receiverInfo.GetValueOrDefault(client.Address.ToString());
            await controller.Connect(client,ready,preferences,exact,cancellation,receiverInfo?.Platform,receiverInfo?.QualityModes==true,deferTrim:skipTrim,hardwareMaxBitrateKbps:receiverInfo?.Hardware?.MaxBitrateKbps);
        }
        finally { _reservations.TrackEnabled(existing); }
    }

    static void VerifySelectedRegions(BoxStatus initial,BoxStatus ready,ReceiverPreferences preferences)
    {
        if(initial.UsesPublishedLayout && !preferences.Eligible(initial).Select(item=>item.RegionId)
            .SequenceEqual(preferences.Eligible(ready).Select(item=>item.RegionId)))throw new BoxRequestException("DISPLAY_CHANGED");
    }

    void VerifyLayout(string layout,int port)
    {
        if(port!=0){_capture.VerifyDisplay(layout);return;}
        if(layout=="mirror"){CaptureGuard.VerifyMirror();return;}
        throw new InvalidOperationException(UiLanguage.Text("扩展模式需要已通过副屏失效停流验收的 Sunshine 组件。", "Extend mode requires a Sunshine component verified to stop streaming when the virtual display is lost."));
    }
    Task ConfigureVirtualDisplays(int needed)=>ConfigureVirtualDisplays(needed,CancellationToken.None,PreferredMonitorPathsFor(_box?.DeviceId));

    internal static Mode[] ExactVirtualModes(IEnumerable<DisplayInfo> displays) => displays
        .Select(DisplayLayoutPlan.ExactProfile).OfType<Profile>()
        .Select(profile=>new Mode(profile.Width,profile.Height,profile.Fps)).Distinct().ToArray();

    static Mode[] MissingVirtualModes(Mode[] desired)
    {
        if (desired.Length == 0) return [];
        var available = WindowsDisplay.FindVirtualDisplays(false).SelectMany(WindowsDisplay.Modes).ToArray();
        return MissingVirtualModes(desired, available);
    }

    internal static Mode[] MissingVirtualModes(Mode[] desired, Mode[] available) => desired.Where(mode =>
        !available.Any(candidate => Profiles.Supports(candidate, new Profile(mode.Width, mode.Height, (int)Math.Round(mode.Rate), 0))))
        .Distinct().ToArray();

    static void RequirePreparedModes(Mode[] desired)
    {
        if (MissingVirtualModes(desired).Length != 0) throw DriverSetup.PreparationRequired();
    }

    // Also used by polling. This helper can only attach existing Windows display paths.
    async Task ConfigureVirtualDisplays(int needed,CancellationToken cancellation,IReadOnlyList<string>? preferredMonitorPaths=null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (WindowsDisplay.DriverStatus() != WindowsDisplay.DriverState.Ready) throw DriverSetup.PreparationRequired();
        if(WindowsDisplay.TryEnableVirtualDisplays(needed,preferredMonitorPaths)){MultiDisplay.InvalidateTopologyCache();return;}
        await WindowsDisplay.EnsurePhysicalPrimary();
        for(var attempt=0;attempt<5;attempt++)
        {
            await Task.Delay(500,cancellation);
            if(WindowsDisplay.FindVirtualDisplays(false).Count>=needed ||
                attempt is 1 or 3 && WindowsDisplay.TryEnableVirtualDisplays(needed,preferredMonitorPaths))
            {
                MultiDisplay.InvalidateTopologyCache();
                return;
            }
        }
        if(VirtualDisplaySetup.ConfiguredCapacity()>=needed)
            throw new InvalidOperationException(Text("Windows 未启用全部所选扩展屏。重新点击连接可重试。", "Windows did not activate all selected displays. Select Connect to retry."));
        throw DriverSetup.PreparationRequired();
    }

    string[] PreferredMonitorPathsFor(string? primaryDeviceId)
    {
        var paths=new List<string>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFromDevice(string? deviceId)
        {
            if(string.IsNullOrWhiteSpace(deviceId))return;
            foreach(var binding in MultiDisplay.ReadSavedBindings(_settingsFolder,deviceId))
                if(!string.IsNullOrWhiteSpace(binding.MonitorPath)&&seen.Add(binding.MonitorPath))
                    paths.Add(binding.MonitorPath);
        }
        AddFromDevice(primaryDeviceId);
        foreach(var (address,controller) in _outputControllers)
        {
            if(!controller.Requested)continue;
            var id=_inventories.GetValueOrDefault(address)?.DeviceId??_receiverInfo.GetValueOrDefault(address)?.DeviceId??_receiverDeviceIds.GetValueOrDefault(address);
            AddFromDevice(id);
        }
        return paths.ToArray();
    }

    sealed record UnifiedExtendedDisplay(
        string TileId,
        string ReceiverAddress,
        LayoutKey Key,
        bool SharedEdid,
        WindowsDisplay.Target Target,
        Profile? DesiredProfile,
        int Width,
        int Height,
        string Label,
        string Sublabel);

    sealed record UnifiedDisplaySnapshot(
        string PhysicalContextKey,
        IReadOnlyList<WindowsDisplay.PhysicalTarget> Physicals,
        WindowsDisplay.PhysicalTarget Primary,
        IReadOnlyList<UnifiedExtendedDisplay> Extended);

    UnifiedDisplaySnapshot? CollectUnifiedDisplaySnapshot(
        string? triggerAddress=null,
        IReadOnlyList<MultiDisplay.PendingOutputApply>? pendingForTrigger=null)
    {
        var physicals=WindowsDisplay.FindPhysicalDisplays();
        var primary=physicals.FirstOrDefault(p=>p.Primary)??physicals.FirstOrDefault();
        if(primary is null)return null;

        var anchors=physicals.Select(p=>new PhysicalAnchor(p.MonitorId??p.Name,DisplayRect.FromRectangle(p.Bounds),p.Primary)).ToArray();
        var contextKey=DisplayTopologyEngine.ComputePhysicalContextKey(anchors);
        var liveVirtuals=WindowsDisplay.FindVirtualDisplays(useCache:pendingForTrigger is not {Count:>0});
        var extended=new List<UnifiedExtendedDisplay>();
        var usedDeviceNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var pendingConnectors=new HashSet<string>(StringComparer.Ordinal);
        if(triggerAddress is not null&&pendingForTrigger is {Count:>0})
        {
            foreach(var item in pendingForTrigger)
                pendingConnectors.Add(item.Connector);
        }

        // 1. All actively connected multi-display outputs across ALL paired receivers.
        foreach(var address in _outputControllers.Keys.Order(StringComparer.Ordinal))
        {
            var ctrl=_outputControllers[address];
            if(!ctrl.Requested||!_pairedReceivers.TryGetValue(address,out var receiverClient))continue;
            var inv=_inventories.GetValueOrDefault(address);
            foreach(var output in ctrl.ActiveOutputs().OrderBy(o=>o.Connector,StringComparer.Ordinal))
            {
                if(address==triggerAddress&&pendingConnectors.Contains(output.Connector))continue;
                var liveTarget=WindowsDisplay.FindLayoutTarget(output.MonitorPath,null,liveVirtuals);
                if(liveTarget is null||!usedDeviceNames.Add(liveTarget.Name))continue;
                var displayInfo=inv?.SelectableDisplays.FirstOrDefault(d=>d.Connector==output.Connector)??inv?.SplitDisplays?.FirstOrDefault(d=>d.Connector==output.Connector);
                var displayNumber=displayInfo?.Number??0;
                var label=displayNumber>0?$"{address} · {output.Connector} (#{displayNumber})":$"{address} · {output.Connector}";
                if(displayInfo!=null)label=$"{(inv?.Config?.Name is {Length:>0} name?name:address)} · {DisplayLabelFor(displayInfo,inv)}";
                var sublabel=$"{output.Profile.Width} × {output.Profile.Height} @ {output.Profile.Fps} Hz";
                extended.Add(new UnifiedExtendedDisplay(
                    TileId:$"{address}|{output.Connector}",
                    ReceiverAddress:address,
                    Key:new LayoutKey(output.DeviceId,receiverClient.Fingerprint,output.Connector,output.EdidSha256),
                    SharedEdid:output.SharedEdid,
                    Target:liveTarget,
                    DesiredProfile:output.Profile,
                    Width:output.Profile.Width,
                    Height:output.Profile.Height,
                    Label:label,
                    Sublabel:sublabel));
            }
        }

        // 2. Pending outputs starting or mode-drifting in the current batch.
        if(triggerAddress is not null&&pendingForTrigger is {Count:>0}&&_pairedReceivers.TryGetValue(triggerAddress,out var triggerClient))
        {
            var inv=_inventories.GetValueOrDefault(triggerAddress);
            foreach(var item in pendingForTrigger.OrderBy(p=>p.Connector,StringComparer.Ordinal))
            {
                var liveTarget=WindowsDisplay.FindLayoutTarget(item.Target.MonitorId,null,liveVirtuals)
                    ?? throw new BoxRequestException("DISPLAY_CHANGED");
                if(!usedDeviceNames.Add(liveTarget.Name))continue;
                var displayInfo=inv?.SelectableDisplays.FirstOrDefault(d=>d.Connector==item.Connector)??inv?.SplitDisplays?.FirstOrDefault(d=>d.Connector==item.Connector);
                var displayNumber=displayInfo?.Number??0;
                var label=displayNumber>0?$"{triggerAddress} · {item.Connector} (#{displayNumber})":$"{triggerAddress} · {item.Connector}";
                if(displayInfo!=null)label=$"{(inv?.Config?.Name is {Length:>0} name?name:triggerAddress)} · {DisplayLabelFor(displayInfo,inv)}";
                var sublabel=$"{item.Profile.Width} × {item.Profile.Height} @ {item.Profile.Fps} Hz";
                extended.Add(new UnifiedExtendedDisplay(
                    TileId:$"{triggerAddress}|{item.Connector}",
                    ReceiverAddress:triggerAddress,
                    Key:new LayoutKey(item.DeviceId,triggerClient.Fingerprint,item.Connector,item.EdidSha256),
                    SharedEdid:item.SharedEdid,
                    Target:liveTarget,
                    DesiredProfile:item.Profile,
                    Width:item.Profile.Width,
                    Height:item.Profile.Height,
                    Label:label,
                    Sublabel:sublabel));
            }
        }

        // 3. Legacy single-display extend session (if active).
        if(_desiredConnection&&_desiredLayout=="extend"&&_client is { } legacyClient)
        {
            var legacyTarget=WindowsDisplay.FindLayoutTarget(_legacyDisplay??_screen?.MonitorId,_screen?.Name,liveVirtuals);
            if(legacyTarget is not null&&usedDeviceNames.Add(legacyTarget.Name))
            {
                var addr=legacyClient.Address.ToString();
                var deviceId=_inventories.GetValueOrDefault(addr)?.DeviceId??_receiverInfo.GetValueOrDefault(addr)?.DeviceId??_receiverDeviceIds.GetValueOrDefault(addr)??"";
                var connector=_box?.Display.Connector is {Length:>0} c?c:"LEGACY";
                var w=_desiredProfile?.Width??legacyTarget.Bounds.Width;
                var h=_desiredProfile?.Height??legacyTarget.Bounds.Height;
                var fps=_desiredProfile?.Fps??60;
                extended.Add(new UnifiedExtendedDisplay(
                    TileId:$"{addr}|{connector}",
                    ReceiverAddress:addr,
                    Key:new LayoutKey(deviceId,legacyClient.Fingerprint,connector,_box?.Display.EdidSha256),
                    SharedEdid:false,
                    Target:legacyTarget,
                    DesiredProfile:_desiredProfile,
                    Width:w,
                    Height:h,
                    Label:$"{addr} · {connector}",
                    Sublabel:$"{w} × {h} @ {fps} Hz"));
            }
        }

        return new UnifiedDisplaySnapshot(contextKey,physicals,primary,extended);
    }

    HashSet<string>? _batchVirtualPaths;

    internal static void IncludePendingVirtualDisplays(List<WindowsDisplay.DisplayPlacement> placements,
        IEnumerable<WindowsDisplay.Target> live,IReadOnlySet<string> batchPaths,IEnumerable<DisplayRect> occupied)
    {
        var placed=placements.Select(item=>item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edge=occupied.MaxBy(rect=>rect.Right);
        foreach(var target in live)
        {
            if(target.MonitorId is not {} path || !batchPaths.Contains(path) || !placed.Add(target.Name))continue;
            // Keep unassigned paths contiguous and out of the way of the saved layout.
            placements.Add(new(target.Name,edge.Right,edge.Y));
            edge=new DisplayRect(edge.Right,edge.Y,target.Bounds.Width,target.Bounds.Height);
        }
    }

    async Task<bool> ApplyUnifiedTopologyAsync(
        string? triggerAddress,
        IReadOnlyList<MultiDisplay.PendingOutputApply> pendingForTrigger,
        CancellationToken cancellation,
        string? overrideProfileId=null,
        IReadOnlyDictionary<string,DisplayRect>? explicitDraft=null)
    {
        if(_cleanedUp||IsDisposed)return false;
        if(pendingForTrigger.Count>0 && await DeferPlaybackForPrivacy())
        {
            _pendingLayoutApply=true;
            return false;
        }
        if(_windowsPower.Locked)
        {
            _pendingLayoutApply=true;
            return false;
        }
        try { await _topologyLock.WaitAsync(cancellation); }
        catch(ObjectDisposedException) { return false; }
        try
        {
            if(_cleanedUp||IsDisposed)return false;
            if(_windowsPower.Locked)
            {
                _pendingLayoutApply=true;
                return false;
            }
            MultiDisplay.InvalidateTopologyCache();
            UnifiedDisplaySnapshot? snapshot;
            for (var attempt=0;;attempt++)
            {
                try { snapshot=CollectUnifiedDisplaySnapshot(triggerAddress,pendingForTrigger); break; }
                catch (BoxRequestException changed) when (changed.Code=="DISPLAY_CHANGED" && pendingForTrigger.Count>0 && attempt<2)
                {
                    // Allow a fresh monitor path to appear, without using a recycled DISPLAY name.
                    await Task.Delay(150,cancellation);
                    if (_cleanedUp || IsDisposed) return false;
                    if (_windowsPower.Locked) { _pendingLayoutApply=true; return false; }
                }
            }
            if(snapshot is null||snapshot.Extended.Count==0)
            {
                _pendingLayoutApply=false;
                return true;
            }

            var fixedAnchors=snapshot.Physicals.Select(p=>DisplayRect.FromRectangle(p.Bounds)).ToArray();
            var primaryRect=DisplayRect.FromRectangle(snapshot.Primary.Bounds);
            var movables=new List<MovableDisplay>(snapshot.Extended.Count);

            if(explicitDraft is not null)
            {
                foreach(var item in snapshot.Extended)
                {
                    if(explicitDraft.TryGetValue(item.TileId,out var draftRect))
                        movables.Add(new MovableDisplay(item.TileId,new DisplayRect(draftRect.X,draftRect.Y,item.Width,item.Height),HasSavedPosition:true));
                    else
                        movables.Add(new MovableDisplay(item.TileId,new DisplayRect(item.Target.Bounds.X,item.Target.Bounds.Y,item.Width,item.Height),HasSavedPosition:true));
                }
            }
            else if(overrideProfileId is not null||_layoutStore.AutoRestore)
            {
                var profile=overrideProfileId is not null
                    ? _layoutStore.GetProfile(overrideProfileId)
                    : _layoutStore.GetActiveProfile(snapshot.PhysicalContextKey);
                var entries=profile?.Entries??[];
                var claimed=new HashSet<int>();
                var edidCounts=snapshot.Extended
                    .Where(e=>!string.IsNullOrWhiteSpace(e.Key.EdidSha256))
                    .GroupBy(e=>(e.ReceiverAddress,Edid:e.Key.EdidSha256!.ToLowerInvariant()))
                    .ToDictionary(g=>g.Key,g=>g.Count());

                foreach(var item in snapshot.Extended)
                {
                    var edidCount=string.IsNullOrWhiteSpace(item.Key.EdidSha256)?0:edidCounts.GetValueOrDefault((item.ReceiverAddress,item.Key.EdidSha256.ToLowerInvariant()));
                    var matchedIdx=DisplayTopologyEngine.MatchEntry(item.Key,item.SharedEdid,entries,claimed,edidCount);
                    if(matchedIdx>=0)
                    {
                        claimed.Add(matchedIdx);
                        var entry=entries[matchedIdx];
                        movables.Add(new MovableDisplay(item.TileId,new DisplayRect(entry.X,entry.Y,item.Width,item.Height),HasSavedPosition:true));
                    }
                    else
                    {
                        // New / unseen extended display defaults to the right of the rightmost display.
                        movables.Add(new MovableDisplay(item.TileId,new DisplayRect(0,0,item.Width,item.Height),HasSavedPosition:false));
                    }
                }
            }
            else
            {
                // AutoRestore disabled: keep current Windows positions and only resolve overlaps/gaps on mode change or detach.
                foreach(var item in snapshot.Extended)
                    movables.Add(new MovableDisplay(item.TileId,new DisplayRect(item.Target.Bounds.X,item.Target.Bounds.Y,item.Width,item.Height),HasSavedPosition:true));
            }

            var resolved=DisplayTopologyEngine.ResolveAndCompact(fixedAnchors,primaryRect,movables);
            var byId=resolved.ToDictionary(r=>r.Id,r=>r.Rect,StringComparer.Ordinal);
            var placements=new List<WindowsDisplay.DisplayPlacement>(snapshot.Extended.Count);
            foreach(var item in snapshot.Extended)
            {
                var rect=byId[item.TileId];
                placements.Add(new WindowsDisplay.DisplayPlacement(item.Target.Name,rect.X,rect.Y,item.DesiredProfile));
            }

            if(_batchVirtualPaths is { Count:>0 } batchPaths)
                IncludePendingVirtualDisplays(placements,WindowsDisplay.FindVirtualDisplays(),batchPaths,
                    fixedAnchors.Concat(byId.Values));
            if(!WindowsDisplay.ApplyModesAndPositions(placements,out var error,_batchVirtualPaths,snapshot.Primary))
            {
                if(pendingForTrigger.Count>0||explicitDraft is not null||overrideProfileId is not null)
                    throw new InvalidOperationException(error??Text("无法应用显示器布局或模式。","Could not apply display layout or mode."));
                return false;
            }

            // A mode commit reloads Windows' saved topology. Recheck even if the driver
            // startup guard already restored the internal panel a moment ago.
            await WindowsDisplay.VerifyPhysicalAnchor(snapshot.Primary.MonitorId);
            var refreshedVirtuals=WindowsDisplay.FindVirtualDisplays(false);
            foreach(var ctrl in _outputControllers.Values)
                ctrl.RefreshRunningTargetBounds(refreshedVirtuals);
            _screen=WindowsDisplay.Find();
            _pendingLayoutApply=false;
            return true;
        }
        finally
        {
            if(!_cleanedUp)
                try { _topologyLock.Release(); } catch(ObjectDisposedException) { }
        }
    }

    void ReleaseLegacyDisplay()
    {
        if(_legacyDisplay is not { } monitor)return;
        if(_reservations.IsAssigned(monitor)){_legacyDisplay=null;return;}
        var target=WindowsDisplay.FindVirtualDisplays(false).FirstOrDefault(display=>StringComparer.OrdinalIgnoreCase.Equals(display.MonitorId,monitor));
        if(target is null){_legacyDisplay=null;return;}
        WindowsDisplay.Recall(target);
        if(WindowsDisplay.DetachVirtualDisplay(target))_legacyDisplay=null;
    }
    record HostState(string Ip,string Fingerprint,string EncryptedToken,string? DeviceId=null);
    internal static void SavePairing(string folder,string ip,string fingerprint,string token,string? deviceId=null)
    {
        Directory.CreateDirectory(folder);
        var temporary=Path.Combine(folder,$"device-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(new HostState(ip,fingerprint,Protect(token),deviceId)));
            File.Move(temporary,Path.Combine(folder,"device.json"),overwrite:true);
        }
        finally { if(File.Exists(temporary))File.Delete(temporary); }
    }
    internal static (string Ip,string Fingerprint,BoxClient Client,string? DeviceId) ReadPairing(string path)
    {
        var state=JsonSerializer.Deserialize<HostState>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        return (state.Ip,state.Fingerprint,new BoxClient(state.Ip,state.Fingerprint,Unprotect(state.EncryptedToken)),state.DeviceId);
    }
    internal static void CleanupReceiverStorage(string settingsFolder,string address,string fingerprint,string? deviceId)
    {
        if(IPAddress.TryParse(address,out var parsed))
        {
            var canonical=parsed.ToString();
            var receiversRoot=Path.GetFullPath(Path.Combine(settingsFolder,"receivers"));
            var receiverDir=Path.GetFullPath(Path.Combine(receiversRoot,canonical));
            if(receiverDir.StartsWith(receiversRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&Directory.Exists(receiverDir))
            {
                try { Directory.Delete(receiverDir,recursive:true); }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                {
                    var deviceFile=Path.Combine(receiverDir,"device.json");
                    try { if(File.Exists(deviceFile))File.Delete(deviceFile); }
                    catch(Exception inner) when(inner is IOException or UnauthorizedAccessException) { }
                }
            }
            var legacyPath=Path.Combine(settingsFolder,"device.json");
            if(File.Exists(legacyPath))
            {
                try
                {
                    var legacyIp=JsonSerializer.Deserialize<HostState>(File.ReadAllText(legacyPath))?.Ip;
                    if(IPAddress.TryParse(legacyIp,out var legacyParsed)&&legacyParsed.Equals(parsed))
                        File.Delete(legacyPath);
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        if(fingerprint is {Length:64}&&fingerprint.All(Uri.IsHexDigit))
        {
            var plansRoot=Path.GetFullPath(Path.Combine(settingsFolder,"receiver-plans"));
            var planPath=Path.GetFullPath(Path.Combine(plansRoot,fingerprint+".json"));
            if(planPath.StartsWith(plansRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            {
                foreach(var candidate in new[]{planPath,planPath+".pending"})
                {
                    try { if(File.Exists(candidate))File.Delete(candidate); }
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
                }
            }
            var lastPath=Path.Combine(settingsFolder,"last-receiver.txt");
            if(File.Exists(lastPath))
            {
                try
                {
                    if(StringComparer.OrdinalIgnoreCase.Equals(File.ReadAllText(lastPath).Trim(),fingerprint))
                        File.Delete(lastPath);
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
            }
        }
        MultiDisplay.DeleteSavedBindings(settingsFolder,deviceId);
        MultiDisplay.RevokeOfflinePairings(settingsFolder,deviceId);
    }

    internal static void CleanupReplacedIdentity(string settingsFolder,string oldFingerprint,string? oldDeviceId,string newFingerprint,string? newDeviceId,DisplayLayoutStore? layoutStore=null)
    {
        if(oldFingerprint is {Length:64}&&oldFingerprint.All(Uri.IsHexDigit)&&
            !StringComparer.OrdinalIgnoreCase.Equals(oldFingerprint,newFingerprint))
        {
            var plansRoot=Path.GetFullPath(Path.Combine(settingsFolder,"receiver-plans"));
            var planPath=Path.GetFullPath(Path.Combine(plansRoot,oldFingerprint+".json"));
            if(planPath.StartsWith(plansRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            {
                foreach(var candidate in new[]{planPath,planPath+".pending"})
                {
                    try { if(File.Exists(candidate))File.Delete(candidate); }
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        if(oldDeviceId is {Length:32}&&oldDeviceId.All(Uri.IsHexDigit)&&
            !StringComparer.OrdinalIgnoreCase.Equals(oldDeviceId,newDeviceId))
        {
            MultiDisplay.DeleteSavedBindings(settingsFolder,oldDeviceId);
            MultiDisplay.RevokeOfflinePairings(settingsFolder,oldDeviceId);
        }
        if(!StringComparer.OrdinalIgnoreCase.Equals(oldFingerprint,newFingerprint))
        {
            if(layoutStore is not null) layoutStore.RemoveReceiver(oldDeviceId,oldFingerprint);
            else new DisplayLayoutStore(settingsFolder).RemoveReceiver(oldDeviceId,oldFingerprint);
        }
    }
    string PairedFolder(string address)=>Path.Combine(_settingsFolder,"receivers",IPAddress.Parse(address).ToString());

    string? LegacyAddress()
    {
        try
        {
            var ip=JsonSerializer.Deserialize<HostState>(File.ReadAllText(_path))?.Ip;
            return IPAddress.TryParse(ip,out var address)?address.ToString():null;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    void RegisterReceiver(BoxClient client)
    {
        var key=client.Address.ToString();
        if(_pairedReceivers.Remove(key,out var previous))previous.Dispose();
        _pairedReceivers[key]=client;
        if(!_outputControllers.ContainsKey(key))
        {
            var ctrl=new MultiDisplay(_settingsFolder,_setup,_reservations)
            {
                OnApplyModesAndLayout=(pending,ct)=>ApplyUnifiedTopologyAsync(key,pending,ct)
            };
            _outputControllers[key]=ctrl;
        }
    }

    void SelectReceiver(string? address)
    {
        if(address!=_client?.Address.ToString())_expandedDisplay=null;
        _client=address is not null?_pairedReceivers.GetValueOrDefault(address):null;
        _box=address is null?null:_inventories.GetValueOrDefault(address);
        _outputCapability=address is not null&&(_receiverInfo.GetValueOrDefault(address)?.OutputStreaming??_box?.Displays is not null);
        _statusMessage=null;_status.Text="";
        if(_client is not null)
        {
            try
            {
                Directory.CreateDirectory(_settingsFolder);
                var path=Path.Combine(_settingsFolder,"last-receiver.txt");
                File.WriteAllText(path+".pending",_client.Fingerprint);
                File.Move(path+".pending",path,overwrite:true);
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
        }
        UpdateProfiles();
        UpdateOutputList();
    }

    void LoadState()
    {
        var anyFailed=false;
        try
        {
            var directory=Path.Combine(_settingsFolder,"receivers");
            var paths=Directory.Exists(directory)?Directory.EnumerateDirectories(directory).Select(dir=>Path.Combine(dir,"device.json")).Where(File.Exists).ToArray():[];
            if(File.Exists(_path))paths=[_path,..paths];
            foreach(var path in paths.OrderBy(path=>path==_path).ThenByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    var state=ReadPairing(path);
                    if(_pairedReceivers.ContainsKey(state.Client.Address.ToString())||
                        _pairedReceivers.Values.Any(client=>client.Fingerprint==state.Client.Fingerprint))
                    {
                        state.Client.Dispose();
                        continue;
                    }
                    if(path==_path&&File.Exists(Path.Combine(PairedFolder(state.Client.Address.ToString()),"device.json")))
                    {
                        state.Client.Dispose();
                        continue;
                    }
                    RegisterReceiver(state.Client);
                    if(state.DeviceId is {Length:32})_receiverDeviceIds[state.Client.Address.ToString()]=state.DeviceId;
                }
                catch { anyFailed=true; }
            }
            foreach(var (address,client) in _pairedReceivers)
            {
                try
                {
                    if(_preferences.HasLegacy(client))_unverifiedPlans.Add(address);
                    else if(_launchHidden&&_preferences.Read(client).Resume)_resumePending.Add(address);
                }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { anyFailed=true; }
            }
            var last=Path.Combine(_settingsFolder,"last-receiver.txt");
            string? fingerprint=null;
            try { if(File.Exists(last))fingerprint=File.ReadAllText(last).Trim(); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
            SelectReceiver(_pairedReceivers.FirstOrDefault(pair=>pair.Value.Fingerprint==fingerprint).Key??_pairedReceivers.Keys.Order(StringComparer.Ordinal).FirstOrDefault());
            if(anyFailed)
            {
                _actionMessage=()=>Text("部分配对凭据无法读取，可重新添加对应接收端。","Some saved pairings could not be loaded. Add the affected receivers again.");
                _actionStatus.Text=_actionMessage();
            }
        }
        catch{SetStatus(()=>Text("无法读取本机配对凭据，请重新配对。","Could not read the saved credentials. Pair again."));}
    }
    [StructLayout(LayoutKind.Sequential)]struct Blob {public int Size;public IntPtr Data;}
    [DllImport("crypt32.dll",SetLastError=true)]static extern bool CryptProtectData(ref Blob input,string? description,IntPtr entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)]static extern bool CryptUnprotectData(ref Blob input,IntPtr description,IntPtr entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("kernel32.dll")]static extern IntPtr LocalFree(IntPtr ptr);
    internal static string Protect(string value)=>Convert.ToBase64String(Crypt(Encoding.UTF8.GetBytes(value),true));internal static string Unprotect(string value)=>Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(value),false));
    static byte[] Crypt(byte[] bytes,bool protect){var input=new Blob{Size=bytes.Length,Data=Marshal.AllocHGlobal(bytes.Length)};try{Marshal.Copy(bytes,0,input.Data,bytes.Length);Blob output;bool ok=protect?CryptProtectData(ref input,"Wyse receiver token",IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,1,out output):CryptUnprotectData(ref input,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,1,out output);if(!ok)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());try{var result=new byte[output.Size];Marshal.Copy(output.Data,result,0,result.Length);return result;}finally{if(output.Data!=IntPtr.Zero&&output.Size>0)Marshal.Copy(new byte[output.Size],0,output.Data,output.Size);LocalFree(output.Data);}}finally{if(input.Data!=IntPtr.Zero&&input.Size>0)Marshal.Copy(new byte[input.Size],0,input.Data,input.Size);Marshal.FreeHGlobal(input.Data);CryptographicOperations.ZeroMemory(bytes);}}
}
