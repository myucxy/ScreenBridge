using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    Window? settingsDialog;
    DesktopSettings? desktopSettings;
    ContentControl? settingsPage;
    Button? settingsDone;
    readonly TextBlock settingsStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = MutedBrush };
    int settingsTab;
    bool renderingSettings;
    Button[] settingsTabs=[];
    ScrollViewer? settingsScroll;

    async Task ShowSettingsAsync()
    {
        if (operation is not null || windowsSession is null) return;
        if (settingsDialog is not null) { settingsDialog.Activate(); return; }
        await RunOperation(() => SettingsAsync("settings-read"));
        if (desktopSettings is null) return;
        var screen = Screens.ScreenFromWindow(this);
        var workW = screen is { Scaling: > 0 } ? screen.WorkingArea.Width / screen.Scaling : 1120;
        var workH = screen is { Scaling: > 0 } ? screen.WorkingArea.Height / screen.Scaling : 720;
        var maxH = Math.Max(360, workH - 44);
        var dialog = Dialog(T("设置与偏好", "Settings and preferences"), Math.Clamp(Math.Min(Bounds.Width - 35, workW - 40), 560, 830));
        dialog.MinWidth = Math.Min(640, Math.Max(500, workW - 40));
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = Math.Clamp(Bounds.Height - 40, Math.Min(470, maxH), Math.Min(680, maxH));
        dialog.CanResize = true;
        dialog.MinHeight = Math.Min(470, maxH);
        settingsDialog = dialog;
        dialog.Content = BuildSettingsPage(dialog.Close);
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && operation is null) { e.Handled = true; dialog.Close(); } };
        dialog.Closing += (_, e) => { if (operation is not null && !closing) e.Cancel = true; };
        await ChooseSettingsTab(settingsTab);
        await dialog.ShowDialog(this);
        if(settingsStatus.Parent is Panel parent)parent.Children.Remove(settingsStatus);
        settingsDialog = null;
        settingsPage = null;settingsScroll=null;settingsTabs=[];settingsDone=null;
    }

    Control BuildSettingsPage(Action close)
    {
        settingsPage=new ContentControl();
        var root=new Grid{ColumnDefinitions=new ColumnDefinitions(chinese?"156,*":"180,*"),ColumnSpacing=14,RowDefinitions=new RowDefinitions("*,Auto"),RowSpacing=12,Margin=new Thickness(15)};
        var menu=new StackPanel{Spacing=6};
        var names=new[]{T("常规","General"),T("设备与诊断","Devices & checks"),T("软件更新","Updates"),T("本机串流","PC streaming")};
        var icons=new[]{"settings","desktop","update","stream"};
        settingsTabs=names.Select((name,index)=>{
            var button=Nav(Action("",()=>ChooseSettingsTab(index)));
            button.Content=Line(Symbol(icons[index]),new TextBlock{Text=name});button.MinHeight=40;
            return button;
        }).ToArray();
        foreach(var index in new[]{0,3,1,2})menu.Children.Add(settingsTabs[index]);
        Place(root,menu,0,0);
        settingsScroll=new ScrollViewer{Content=settingsPage,HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled};
        Place(root,settingsScroll,1,0);
        var done=Action(T("完成","Done"),()=>{close();return Task.CompletedTask;});Primary(done);done.MinWidth=80;
        settingsDone=done;
        Place(root,Pair(settingsStatus,done),0,1,2);
        return root;
    }

    Task ChooseSettingsTab(int index)
    {
        settingsTab = index;
        for(var i=0;i<settingsTabs.Length;i++)settingsTabs[i].Background=i==index?SelectedBrush:Avalonia.Media.Brushes.Transparent;
        if(settingsScroll!=null)settingsScroll.Offset=default;
        RenderSettings();
        return Task.CompletedTask;
    }

    void RenderSettings()
    {
        if (settingsPage is null || desktopSettings is not { } settings) return;
        renderingSettings = true;
        try
        {
            var panel = new StackPanel { Spacing = 10 };
            switch (settingsTab)
            {
                case 0: BuildGeneralSettings(panel, settings); break;
                case 1: BuildDeviceSettings(panel, settings); break;
                case 2: BuildUpdateSettings(panel, settings); break;
                case 3: BuildDeviceSettings(panel, settings,streaming:true); break;
            }
            settingsStatus.Text = settings.Message;
            settingsPage.Content = panel;
        }
        finally { renderingSettings = false; }
    }

    void BuildGeneralSettings(StackPanel panel, DesktopSettings settings)
    {
        var zh=Action("简体中文",()=>ChangeDesktopLanguageAsync("zh-CN"));var en=Action("English",()=>ChangeDesktopLanguageAsync("en"));
        var current=settings.Language=="zh-CN"?zh:en;current.Background=SelectedBrush;current.Foreground=AccentBrush;current.BorderBrush=AccentBrush;
        var languages=Buttons(zh,en);
        panel.Children.Add(SettingsCard(T("界面语言", "Interface language"),
            Hint(T("切换后立即生效，并自动保存在本机设置中。", "Changes apply immediately and are saved on this computer.")), languages));
        panel.Children.Add(SettingsCard(T("启动与快捷方式", "Startup and shortcuts"),
            Preference(T("登录 Windows 时自动启动（静默进托盘）", "Start at Windows sign-in (minimized to tray)"), settings.LaunchAtSignIn, "settings-startup"),
            Buttons(SettingButton(settings.ShortcutOnDesktop ? T("移除桌面快捷方式", "Remove desktop shortcut") : T("创建桌面快捷方式", "Create desktop shortcut"), "settings-desktop-shortcut"),
                SettingButton(settings.ShortcutInStartMenu ? T("移除开始菜单快捷方式", "Remove Start Menu shortcut") : T("创建开始菜单快捷方式", "Create Start Menu shortcut"), "settings-start-menu-shortcut")),
            Hint(T($"当前程序位置：{settings.InstallPath}", $"Current location: {settings.InstallPath}"))));
    }

    void BuildDeviceSettings(StackPanel panel, DesktopSettings settings,bool streaming=false)
    {
        var address = settings.Address;
        var fingerprint = settings.Fingerprint;
        var entries=devices.Where(item=>item.Paired).ToArray();
        var chooser=new ComboBox{HorizontalAlignment=Avalonia.Layout.HorizontalAlignment.Stretch,
            ItemsSource=entries.Select(item=>$"{DisplayName(item)} · {item.Address}").ToArray(),SelectedIndex=Array.FindIndex(entries,item=>item.Address==address)};
        chooser.SelectionChanged+=async (_,_)=>{
            if(renderingSettings||chooser.SelectedIndex<0)return;
            if(operation!=null){RenderSettings();return;}
            var entry=entries[chooser.SelectedIndex];
            await RunOperation(()=>SettingsAsync("settings-read",entry.Address,entry.Fingerprint));
            if(desktopSettings?.Fingerprint!=entry.Fingerprint)RenderSettings();
        };
        if(streaming)
        {
            BuildStreamingSettings(panel,settings,chooser,entries.Length>0);
            return;
        }
        panel.Children.Add(entries.Length > 0 ? Field(T("目标接收端","Target receiver"),chooser) : Hint(T("未添加接收端","No receivers added")));
        BuildDiagnostics(panel,settings,entries,address,fingerprint);
    }

    void BuildStreamingSettings(StackPanel panel,DesktopSettings settings,ComboBox chooser,bool hasReceivers)
    {
        var address=settings.Address;var fingerprint=settings.Fingerprint;
        var modes = new[] { T("扩展桌面", "Extend desktop"), T("复制主屏", "Mirror primary") };
        string[] perf = ["balanced", "low_latency", "sharp_text"];
        var displayMode = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, ItemsSource = modes, SelectedIndex = settings.Mirror ? 1 : 0 };
        displayMode.SelectionChanged += async (_, _) =>
        {
            if (!renderingSettings && displayMode.SelectedIndex >= 0)
                await RunOperation(() => SettingsAsync("settings-mirror", address, fingerprint, value: displayMode.SelectedIndex == 1));
        };
        var performance = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, ItemsSource = new[] { T("均衡（推荐 · 静止降帧）", "Balanced (recommended · idle drop)"),
            T("极速低延迟（去垂直同步 · 有线推荐）", "Ultra-low latency (no VSync · wired)"), T("文字锐利（Win64 4:4:4 · 自动回退）", "Sharp text (Win64 4:4:4 · auto fallback)") },
            SelectedIndex = Math.Max(0, Array.IndexOf(perf, settings.Performance)) };
        performance.SelectionChanged += async (_, _) =>
        {
            if (!renderingSettings && performance.SelectedIndex >= 0)
                await RunOperation(() => SettingsAsync("settings-performance", name: perf[performance.SelectedIndex]));
        };
        var experimental = Preference(T("启用 75 Hz 高刷新率模式（2K / 4K 60 Hz 已默认支持）", "Enable 75 Hz modes (2K / 4K 60 Hz enabled by default)"),
            settings.Experimental, "settings-experimental", address, fingerprint);
        experimental.IsEnabled = address is not null;
        panel.Children.Add(SettingsCard(T("本机串流", "PC streaming"),Field(T("显示方式 · 全局","Display mode · Global"),displayMode),
            Hint(T("复制主屏仅连接当前设备。扩展桌面按勾选的方案连接。","Mirroring targets one receiver. Extend uses the selected plan.")),
            Field(T("性能与画质档位 · 所有设备 · 下次连接生效", "Performance & quality · All devices · Next connection"),performance)));
        panel.Children.Add(SettingsCard(T("设备刷新率", "Receiver refresh rate"),
            hasReceivers ? Field(T("目标接收端","Target receiver"),chooser) : Hint(T("添加接收端后可为每台设备配置刷新率。","Add a receiver to configure per-device refresh rates.")),
            experimental, Hint(settings.Dpi)));
    }

    void BuildDiagnostics(StackPanel panel,DesktopSettings settings,ReceiverEntry[] entries,string? address,string? fingerprint)
    {
        var current=entries.FirstOrDefault(item=>item.Address==address);
        var currentReceiver=current is null?null:inventory.GetValueOrDefault(current.Id);
        if(current!=null && currentReceiver?.Config!=null)
        {
            var items = new List<Control>
            {
                Hint(T("在左侧选择设备，打开「接收端设置」即可修改名称、熄屏时间、方向和分屏。",
                    "Select the device in the sidebar and open Receiver settings to edit its name, standby time, orientation and regions."))
            };
            if (settings.WakeSupported)
                items.Add(SettingButton(T("唤醒屏幕", "Wake screen"), "settings-wake", address, fingerprint));
            panel.Children.Add(SettingsCard(T("接收端设置","Receiver settings"), items.ToArray()));
        }
        else if (settings.PowerSupported)
        {
            int[] options = [60, 120, 300, 600, 0];
            var idle = new ComboBox { ItemsSource = options.Select(seconds => seconds == 0 ? T("保持亮屏", "Never") :
                T($"{seconds / 60} 分钟", $"{seconds / 60} min")).ToArray(), SelectedIndex = Array.IndexOf(options, settings.IdleSeconds ?? 120) };
            idle.SelectionChanged += async (_, _) =>
            {
                if (!renderingSettings && idle.SelectedIndex >= 0)
                    await RunOperation(() => SettingsAsync("settings-idle", address, fingerprint, number: options[idle.SelectedIndex]));
            };
            var powerControls = new List<Control> { Field(T("自动熄屏", "Standby timeout"), idle) };
            if (settings.WakeSupported)
                powerControls.Add(SettingButton(T("唤醒屏幕", "Wake screen"), "settings-wake", address, fingerprint));
            panel.Children.Add(SettingsCard(T("接收端电源", "Receiver display power"), Buttons(powerControls.ToArray())));
        }

        var pair = SettingButton(T("视频配对", "Pair video"), "settings-pair-video", address, fingerprint);
        pair.IsEnabled = address is not null;
        var targetStreaming = currentReceiver is { Requested: true, Online: true } && currentReceiver.Outputs.Any(o => o.Local && !o.Occupied && o.State is "streaming" or "rendering_unverified");
        var touch = Action(settings.TouchActive ? T("关闭接收端触控", "Stop receiver touch") : T("允许当前接收端触控", "Allow receiver touch"), async () =>
        {
            if (settings.TouchActive || await ConfirmSettingsAsync(T("触控回传", "Touch return"),
                T($"允许 {address} 在本次连接中操作对应的扩展屏？", $"Allow {address} to control its extended displays for this connection?")))
                await RunOperation(() => SettingsAsync("settings-touch", address, fingerprint));
        });
        touch.IsEnabled = settings.TouchActive || (settings.TouchSupported && targetStreaming);
        if (!touch.IsEnabled && settings.TouchSupported)
            ToolTip.SetTip(touch, T("需先以扩展模式连接此接收端。", "Connect this receiver in extend mode first."));
        var remove = Action(T("移除接收端", "Remove receiver"), async () =>
        {
            if (address is null || !await ConfirmSettingsAsync(T("移除接收端", "Remove receiver"), T($"移除 {address} 并清理本机配置？", $"Remove {address} and clear its local settings?"))) return;
            await RunOperation(async () => { await SendDashboardAsync("remove", address, fingerprint); await ShowAllDisplaysAsync(); await SettingsAsync("settings-read"); });
        });
        remove.Foreground = DangerBrush;
        remove.BorderBrush = Avalonia.Media.Brush.Parse("#5A2C30");
        remove.IsEnabled = address is not null;
        panel.Children.Add(SettingsCard(T("Windows 环境与诊断", "Windows setup and diagnostics"),
            Hint(settings.Readiness),
            Buttons(SettingButton(T("Windows 显示设置", "Windows display settings"), "settings-display"),
                SettingButton(T("召回窗口", "Bring back windows"), "settings-recall"),
                SettingButton(T("一键准备 Windows", "Prepare Windows"), "settings-prepare"), pair,
                SettingButton(T("串流日志", "Streaming log"), "settings-log"),
                SettingButton(T("允许专用网络连接", "Allow private LAN"), "settings-network")), Buttons(touch, remove)));
    }

    void BuildUpdateSettings(StackPanel panel, DesktopSettings settings)
    {
        var actions = Buttons(SettingButton(T("检查更新", "Check for updates"), "settings-update-check"));
        if (settings.ClientUpdateAvailable && settings.PendingVersion is null)
            actions.Children.Add(SettingButton(T("下载更新", "Download update"), "settings-update-download"));
        if (settings.PendingVersion is { } pending)
        {
            actions.Children.Add(Action(T("立即重启并更新", "Restart and update"), async () =>
            {
                if (await ConfirmSettingsAsync(T("立即重启并更新", "Restart and update"),
                    T($"重启屏桥并更新至 v{pending}？正在使用的连接将短暂断开。", $"Restart ScreenBridge to install v{pending}? Current streams will disconnect briefly.")))
                    await RunOperation(() => SettingsAsync("settings-update-restart"));
            }));
            actions.Children.Add(SettingButton(settings.ApplyOnExit ? T("取消退出时自动更新", "Cancel update on exit") :
                T("退出时自动更新", "Update on exit"), "settings-update-on-exit"));
        }
        if (settings.ReleaseNotes is not null) actions.Children.Add(Action(T("更新说明", "Release notes"), () => ShowReleaseNotesAsync(settings.ReleaseNotes)));
        panel.Children.Add(SettingsCard(T("软件更新", "Software updates"), Hint(settings.ClientVersion), Hint(settings.ClientStatus), actions,
            Preference(T("启动时自动检查新版本", "Check for updates on startup"), settings.AutoCheck, "settings-auto-update"),
            Preference(T("包含预发布测试版（Pre-release）", "Include pre-release builds"), settings.Prerelease, "settings-prerelease")));

        var devices = new StackPanel { Spacing = 8, Children = { Section(T("接收端更新", "Receiver updates")) } };
        if (settings.Receivers.Length == 0) devices.Children.Add(Hint(T("未添加接收端", "No receivers")));
        foreach (var receiver in settings.Receivers)
        {
            var row = Buttons();
            if (receiver.Online && !receiver.Updating)
            {
                if (receiver.RemoteUpdate)
                {
                    if (receiver.StagedVersion is not null)
                    {
                        row.Children.Add(ReceiverUpdateButton(T("立即安装", "Install now"), "settings-receiver-apply", receiver, confirm: true));
                        row.Children.Add(ReceiverUpdateButton(T("取消待重启更新", "Cancel staged update"), "settings-receiver-cancel", receiver));
                    }
                    else if (receiver.TargetVersion is not null)
                    {
                        row.Children.Add(ReceiverUpdateButton(T("立即升级", "Update now"), "settings-receiver-install", receiver, confirm: true));
                        row.Children.Add(ReceiverUpdateButton(T("下次重启升级", "Update on next reboot"), "settings-receiver-stage", receiver));
                    }
                    row.Children.Add(Action(T("上传本地 .deb", "Upload local .deb"), () => UploadDebAsync(receiver)));
                }
                else if (receiver.TargetVersion is not null)
                    row.Children.Add(SettingButton(T("查看下载页面", "Open download page"), "settings-release-page"));
            }
            var target = receiver.StagedVersion ?? receiver.TargetVersion;
            var label = target is null ? receiver.Version : $"{receiver.Version} → {target}";
            if (!receiver.Online) label += T(" · 离线", " · Offline");
            else if (receiver.Updating) label += T(" · 正在升级", " · Updating");
            else if (target is null && settings.ReleaseChecked) label += T(" · 已是最新版本", " · Up to date");
            var matched = this.devices.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Fingerprint, receiver.Fingerprint));
            var cardTitle = matched is not null
                ? $"{DisplayName(matched)} · {PlatformName(receiver.Platform)} · {receiver.Address}"
                : $"{receiver.Address} · {PlatformName(receiver.Platform)}";
            var cardItems = row.Children.Count > 0 ? new Control[] { Hint(label), row } : [Hint(label)];
            devices.Children.Add(SettingsCard(cardTitle, cardItems));
        }
        panel.Children.Add(Card(devices));
    }

    Border SettingsCard(string title, params Control[] content)
    {
        var panel = new StackPanel { Spacing = 7, Children = { Section(title) } };
        foreach (var child in content) panel.Children.Add(child);
        return Card(panel);
    }

    CheckBox Preference(string label, bool initial, string action, string? address = null, string? fingerprint = null)
    {
        var box = new CheckBox { Content = new TextBlock{Text=label,TextWrapping=Avalonia.Media.TextWrapping.Wrap}, IsChecked = initial };
        box.IsCheckedChanged += async (_, _) =>
        {
            if (!renderingSettings) await RunOperation(() => SettingsAsync(action, address, fingerprint, value: box.IsChecked));
        };
        return box;
    }

    Button SettingButton(string label, string action, string? address = null, string? fingerprint = null) =>
        Action(label, () => RunOperation(() => SettingsAsync(action, address, fingerprint)));

    Button ReceiverUpdateButton(string label, string action, DesktopDeviceUpdate receiver, bool confirm = false) => Action(label, async () =>
    {
        if (confirm && !await ConfirmSettingsAsync(label, T($"更新 {receiver.Address} 时，其会话将短暂重启。", $"The session on {receiver.Address} will restart briefly during the update."))) return;
        await RunOperation(() => SettingsAsync(action, receiver.Address, receiver.Fingerprint));
    });

    async Task UploadDebAsync(DesktopDeviceUpdate receiver)
    {
        if (settingsDialog is null) return;
        var files = await settingsDialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("选择已签名的接收端 .deb 安装包", "Select a signed receiver .deb package"),
            FileTypeFilter = [new FilePickerFileType("Debian package") { Patterns = ["*.deb"] }]
        });
        if (files.Count != 1 || files[0].TryGetLocalPath() is not { } path) return;
        if (!await ConfirmSettingsAsync(T("上传本地 .deb", "Upload local .deb"),
            T($"将上传并暂存 {Path.GetFileName(path)} 到 {receiver.Address}（需同目录包含签名校验文件）。确定继续？",
              $"Upload and stage {Path.GetFileName(path)} to {receiver.Address} (requires checksum and signature files in the same folder)?"))) return;
        await RunOperation(() => SettingsAsync("settings-receiver-upload", receiver.Address, receiver.Fingerprint, name: path));
    }

    async Task<bool> ConfirmSettingsAsync(string title, string description)
    {
        var dialog = Dialog(title);
        var confirm = Action(T("确定", "Confirm"), () => Close(true));
        Primary(confirm);
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(false); }
            else if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; dialog.Close(true); }
        };
        dialog.Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = { Hint(description),
            Buttons(Action(T("取消", "Cancel"), () => Close(false)), confirm) } };
        return await dialog.ShowDialog<bool>(settingsDialog ?? this);

        Task Close(bool value) { dialog.Close(value); return Task.CompletedTask; }
    }

    Task ShowReleaseNotesAsync(string notes)
    {
        var screen = Screens.ScreenFromWindow(this);
        var workH = screen is { Scaling: > 0 } ? screen.WorkingArea.Height / screen.Scaling : 720;
        var dialog = Dialog(T("更新说明", "Release notes"), 620);
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(); } };
        var closeBtn = Action(T("关闭", "Close"), () => { dialog.Close(); return Task.CompletedTask; });
        Primary(closeBtn);
        closeBtn.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 10, Children =
        {
            new ScrollViewer { MaxHeight = Math.Clamp(workH - 150, 220, 440), Content = new TextBlock { Text = notes,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap } },
            closeBtn
        } };
        return dialog.ShowDialog(settingsDialog ?? this);
    }

    string SettingsProgressText(string action) => action switch
    {
        "settings-update-check" => T("正在检查更新…", "Checking for updates…"),
        "settings-update-download" => T("正在下载并校验更新…", "Downloading and verifying update…"),
        "settings-receiver-stage" or "settings-receiver-install" or "settings-receiver-apply" or "settings-receiver-upload" => T("正在处理接收端更新，请稍候…", "Processing receiver update…"),
        "settings-prepare" => T("正在准备 Windows 串流环境…", "Preparing Windows environment…"),
        "settings-pair-video" => T("正在执行视频配对…", "Pairing video stream…"),
        "settings-network" => T("正在配置防火墙规则…", "Configuring firewall rules…"),
        _ => T("正在应用设置…", "Applying settings…")
    };

    async Task SettingsAsync(string action, string? address = null, string? fingerprint = null, string? name = null, bool? value = null, int? number = null)
    {
        if (windowsSession is not { } session) return;
        if (settingsPage is not null) settingsPage.IsEnabled = false;
        if (settingsDone is not null) { settingsDone.IsEnabled = false; settingsDone.Content = T("处理中…", "Working…"); }
        if (action != "settings-read") settingsStatus.Text = SettingsProgressText(action);
        try
        {
            if(settingsDialog!=null && address==null && action is not ("settings-read" or "settings-language"))
            {address=desktopSettings?.Address;fingerprint=desktopSettings?.Fingerprint;}
            var reply = await session.SendAsync(new DesktopCommand(action, address, fingerprint, Value: value, Name: name, Number: number));
            if (reply.Settings is { } updated) desktopSettings = updated;
            ApplyDashboardReply(reply);
            RenderSettings();
            if (reply.Restarting)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(RequestDesktopExit);
            }
        }
        catch (Exception error)
        {
            RenderSettings();
            settingsStatus.Text = error.Message;
            if (error is not InvalidOperationException) throw;
        }
        finally
        {
            if (settingsPage is not null) settingsPage.IsEnabled = true;
            if (settingsDone is not null) { settingsDone.IsEnabled = true; settingsDone.Content = T("完成", "Done"); }
        }
    }
}
