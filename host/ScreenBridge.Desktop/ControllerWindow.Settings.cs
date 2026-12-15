using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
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

    Task ShowSettingsAsync()=>ShowSettingsAsync(null);
    string? updateTarget;
    async Task ShowSettingsAsync(string? targetFingerprint)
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
        dialog.Height = Math.Clamp(Bounds.Height - 40, Math.Min(506, maxH), Math.Min(716, maxH));
        dialog.CanResize = true;
        dialog.MinHeight = Math.Min(506, maxH);
        updateTarget=targetFingerprint;
        if (updateTarget!=null) settingsTab=2;
        settingsDialog = dialog;
        dialog.SetBody(BuildSettingsPage(dialog.Close));
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && operation is null) { e.Handled = true; dialog.Close(); } };
        dialog.Closing += (_, e) => { if (operation is not null && !closing) e.Cancel = true; };
        await ChooseSettingsTab(settingsTab);
        await dialog.ShowDialog(this);
        updateTarget=null;
        if(settingsStatus.Parent is Panel parent)parent.Children.Remove(settingsStatus);
        settingsDialog = null;
        settingsPage = null;settingsScroll=null;settingsTabs=[];settingsDone=null;
    }

    Control BuildSettingsPage(Action close)
    {
        settingsPage=new ContentControl();
        var root=new Grid{ColumnDefinitions=new ColumnDefinitions(chinese?"156,*":"180,*"),ColumnSpacing=14,RowDefinitions=new RowDefinitions("*,Auto"),RowSpacing=12,Margin=new Thickness(15)};
        var menu=new StackPanel{Spacing=6};
        var names=new[]{T("常规","General"),T("本机诊断","PC diagnostics"),T("软件更新","Updates"),T("本机串流","PC streaming")};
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
                case 1: BuildDiagnostics(panel, settings); break;
                case 2: BuildUpdateSettings(panel, settings); break;
                case 3: BuildStreamingSettings(panel, settings); break;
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

    void BuildStreamingSettings(StackPanel panel,DesktopSettings settings)
    {
        var modes = new[] { T("扩展桌面", "Extend desktop"), T("复制主屏", "Mirror primary") };
        string[] perf = ["balanced", "low_latency", "sharp_text"];
        var displayMode = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, ItemsSource = modes, SelectedIndex = settings.Mirror ? 1 : 0 };
        displayMode.SelectionChanged += async (_, _) =>
        {
            if (!renderingSettings && displayMode.SelectedIndex >= 0)
                await RunOperation(() => SettingsAsync("settings-mirror", value: displayMode.SelectedIndex == 1));
        };
        var performance = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, ItemsSource = new[] { T("均衡（推荐 · 静止降帧）", "Balanced (recommended · idle drop)"),
            T("极速低延迟（去垂直同步 · 有线推荐）", "Ultra-low latency (no VSync · wired)"), T("文字锐利（Win64 4:4:4 · 自动回退）", "Sharp text (Win64 4:4:4 · auto fallback)") },
            SelectedIndex = Math.Max(0, Array.IndexOf(perf, settings.Performance)) };
        performance.SelectionChanged += async (_, _) =>
        {
            if (!renderingSettings && performance.SelectedIndex >= 0)
                await RunOperation(() => SettingsAsync("settings-performance", name: perf[performance.SelectedIndex]));
        };
        panel.Children.Add(SettingsCard(T("本机串流", "PC streaming"),Field(T("显示方式 · 全局","Display mode · Global"),displayMode),
            Hint(T("复制主屏仅连接当前设备。扩展桌面按勾选的方案连接。","Mirroring targets one receiver. Extend uses the selected plan.")),
            Field(T("性能与画质档位 · 所有设备 · 下次连接生效", "Performance & quality · All devices · Next connection"),performance),
            new StackPanel { Spacing = 4, Children = {
                Preference(T("在接收端画面显示性能叠加信息", "Show performance overlay on receiver"), settings.PerformanceOverlay, "settings-performance-overlay"),
                Hint(T("支持此功能的接收端将在下次连接或重连时应用设置。", "Applies on the next connection or reconnect to a supported receiver."))
            }},
            new StackPanel { Spacing = 4, Children = {
                Preference(T("检测到其他远控隐私屏时自动遮蔽扩展屏", "Auto-hide extended displays on remote privacy screen"), settings.PrivacyScreenCover, "settings-privacy-screen-cover"),
                Hint(T("检测到 UU 远程等全屏防截屏隐私遮罩时，自动隐藏接收端画面并在关闭后恢复，不断开连接。", "Automatically hides receiver video when another remote tool enables a fullscreen anti-capture privacy screen, and resumes when it closes."))
            }}));
    }

    void BuildDiagnostics(StackPanel panel,DesktopSettings settings)
    {
        var prepare = SettingButton(T("一键准备 Windows", "Prepare Windows"), "settings-prepare");
        prepare.IsEnabled = settings.CanChangeGpu;
        panel.Children.Add(SettingsCard(T("Windows 环境", "Windows environment"),
            Hint(string.IsNullOrWhiteSpace(settings.Readiness) ? T("检查虚拟显示驱动和采集服务。", "Check the virtual display driver and capture service.") : settings.Readiness),
            Buttons(prepare, SettingButton(T("允许专用网络连接", "Allow private LAN"), "settings-network"))));
        panel.Children.Add(RenderGpuCard(settings));
        panel.Children.Add(SettingsCard(T("显示与窗口", "Displays and windows"),
            Hint(T("召回会将本机所有虚拟屏上的窗口移回实体屏。", "Recall moves windows from all virtual displays back to a physical display.")),
            Buttons(SettingButton(T("Windows 显示设置", "Windows display settings"), "settings-display"),
                SettingButton(T("召回窗口", "Recall windows"), "settings-recall"))));
        panel.Children.Add(SettingsCard(T("本机串流日志", "PC streaming log"),
            Hint(T("打开这台电脑最近一次串流的日志，可能来自其他接收端。", "Opens the most recent stream log across all receivers on this PC.")),
            SettingButton(T("打开日志", "Open log"), "settings-log")));
    }

    Border RenderGpuCard(DesktopSettings settings)
    {
        var controls = new StackPanel { Spacing = 6 };
        var options = settings.GpuOptions ?? [];
        foreach (var gpu in options)
        {
            var kind = gpu.Discrete ? T("独显", "Discrete") : T("核显", "Integrated");
            var capability = gpu.HasHardwareEncoder ? T("硬编可用", "HW encode") : T("无硬编", "No HW encode");
            var line = Hint($"{gpu.Name} · {kind} · {capability}" + (gpu.Selectable ? "" : T(" · 名称无法唯一指定", " · Cannot select by name")));
            if (gpu.Name == settings.CurrentGpuPreference) line.Foreground = AccentBrush;
            controls.Children.Add(line);
        }
        var driverDefault = T("恢复驱动默认", "Driver default");
        var resolved = settings.RecommendedGpu ?? T("驱动默认", "Driver default");
        if (!settings.CanChangeGpu)
            controls.Children.Add(new TextBlock { Text = T("请先断开全部串流后再切换虚拟屏渲染显卡。",
                "Disconnect all streams before changing the virtual display render GPU."), Foreground = WarningBrush, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        AddAction("auto", T($"自动（优先有硬编的独显） → {resolved}", $"Auto (prefer discrete HW encoder) → {resolved}"), settings.RecommendedGpu);
        foreach (var gpu in options.Where(g => g.Selectable && g.ManualMode != null).OrderBy(g => g.Discrete))
            AddAction(gpu.ManualMode!, gpu.Discrete ? T($"切换独显 ({gpu.Name})", $"Use discrete ({gpu.Name})") :
                T($"切换核显 ({gpu.Name})", $"Use integrated ({gpu.Name})"), gpu.Name);
        AddAction("default", driverDefault, null);
        controls.Children.Add(Hint(T("按厂商检测 H.264 硬编。实际编码器请在连接后查看。",
            "H.264 support is detected by vendor. Check the active encoder after connecting.")));
        return SettingsCard(T("虚拟屏渲染显卡", "Virtual display render GPU"),
            Hint(T("主机显卡与虚拟屏归属 · ", "Host GPU & virtual display adapter · ") +
                (string.IsNullOrWhiteSpace(settings.GpuSummary) ? T("未读取", "Unavailable") : settings.GpuSummary)), controls);

        void AddAction(string mode, string label, string? target)
        {
            var button = Action(label, async () =>
            {
                if (operation != null || desktopSettings?.CanChangeGpu != true) return;
                if (!await ConfirmSettingsAsync(T("应用渲染显卡", "Apply render GPU"), label + "\n\n" +
                    T("虚拟屏会短暂断开并重新连接。需要通过 Windows 管理员授权（UAC）。确定继续？",
                      "Virtual displays will briefly disconnect and reconnect. Windows administrator approval (UAC) is required. Continue?"))) return;
                await RunOperation(() => SettingsAsync("settings-apply-gpu", name:mode, value:true, expectedGpu:target));
            });
            button.Tag = "gpu-" + mode;
            button.IsEnabled = settings.CanChangeGpu;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Content = new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            controls.Children.Add(button);
        }
    }

    WrapPanel UpdateButtons(IEnumerable<Button> buttons)
    {
        var row = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var button in buttons)
        {
            button.MinWidth = chinese ? 96 : 148;
            button.MinHeight = 36;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            row.Children.Add(button);
        }
        return row;
    }

    void BuildUpdateSettings(StackPanel panel, DesktopSettings settings)
    {
        var actions = new List<Button> { SettingButton(T("检查更新", "Check for updates"), "settings-update-check") };
        if (settings.ClientUpdateAvailable && settings.PendingVersion is null)
            actions.Add(SettingButton(T("下载更新", "Download update"), "settings-update-download"));
        if (settings.PendingVersion is { } pending)
        {
            actions.Add(Action(T("立即重启并更新", "Restart and update"), async () =>
            {
                if (await ConfirmSettingsAsync(T("立即重启并更新", "Restart and update"),
                    T($"重启屏桥并更新至 v{pending}？正在使用的连接将短暂断开。", $"Restart ScreenBridge to install v{pending}? Current streams will disconnect briefly.")))
                    await RunOperation(() => SettingsAsync("settings-update-restart"));
            }));
            actions.Add(SettingButton(settings.ApplyOnExit ? T("取消退出时自动更新", "Cancel update on exit") :
                T("退出时自动更新", "Update on exit"), "settings-update-on-exit"));
        }
        if (settings.ReleaseNotes is not null) actions.Add(Action(T("更新说明", "Release notes"), () => ShowReleaseNotesAsync(settings.ReleaseNotes)));
        panel.Children.Add(SettingsCard(T("软件更新", "Software updates"), Hint(settings.ClientVersion), Hint(settings.ClientStatus), UpdateButtons(actions),
            Preference(T("启动时自动检查新版本", "Check for updates on startup"), settings.AutoCheck, "settings-auto-update"),
            Preference(T("包含预发布测试版（Pre-release）", "Include pre-release builds"), settings.Prerelease, "settings-prerelease")));

        var devices = new StackPanel { Spacing = 8, Children = { Section(T("接收端更新", "Receiver updates")) } };
        if (settings.Receivers.Length == 0) devices.Children.Add(Hint(T("未添加接收端", "No receivers")));
        foreach (var receiver in settings.Receivers)
        {
            var row = new List<Button>();
            if (receiver.Online && !receiver.Updating)
            {
                if (receiver.RemoteUpdate)
                {
                    if (receiver.StagedVersion is not null)
                    {
                        row.Add(ReceiverUpdateButton(T("立即安装", "Install now"), "settings-receiver-apply", receiver, confirm: true));
                        row.Add(ReceiverUpdateButton(T("取消待重启更新", "Cancel staged update"), "settings-receiver-cancel", receiver));
                    }
                    else if (receiver.TargetVersion is not null)
                    {
                        row.Add(ReceiverUpdateButton(T("立即升级", "Update now"), "settings-receiver-install", receiver, confirm: true));
                        row.Add(ReceiverUpdateButton(T("下次重启升级", "Update on next reboot"), "settings-receiver-stage", receiver));
                    }
                    row.Add(Action(T("上传本地 .deb", "Upload local .deb"), () => UploadDebAsync(receiver)));
                }
                else if (receiver.TargetVersion is not null)
                    row.Add(SettingButton(T("查看下载页面", "Open download page"), "settings-release-page"));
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
            var cardItems = row.Count > 0 ? new Control[] { Hint(label), UpdateButtons(row) } : [Hint(label)];
            var card = SettingsCard(cardTitle, cardItems);
            devices.Children.Add(card);
            if (StringComparer.OrdinalIgnoreCase.Equals(updateTarget,receiver.Fingerprint))
            {
                card.BorderBrush=AccentBrush;
                Avalonia.Threading.Dispatcher.UIThread.Post(()=>
                {
                    if (settingsTab==2 && card.IsEffectivelyVisible) card.BringIntoView();
                },Avalonia.Threading.DispatcherPriority.Loaded);
            }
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
        var box = new CheckBox {
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, IsChecked = initial
        };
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
        var dialog = Dialog(title, cancelResult: false);
        var confirm = Action(T("确定", "Confirm"), () => Close(true));
        Primary(confirm);
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(false); }
            else if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; dialog.Close(true); }
        };
        dialog.SetBody(new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = { Hint(description),
            Buttons(Action(T("取消", "Cancel"), () => Close(false)), confirm) } });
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
        dialog.SetBody(new StackPanel { Margin = new Thickness(16), Spacing = 10, Children =
        {
            new ScrollViewer { MaxHeight = Math.Clamp(workH - 186, 220, 440), Content = new TextBlock { Text = notes,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap } },
            closeBtn
        } });
        return dialog.ShowDialog(settingsDialog ?? this);
    }

    string SettingsProgressText(string action) => action switch
    {
        "settings-update-check" => T("正在检查更新…", "Checking for updates…"),
        "settings-update-download" => T("正在下载并校验更新…", "Downloading and verifying update…"),
        "settings-receiver-stage" or "settings-receiver-install" or "settings-receiver-apply" or "settings-receiver-upload" => T("正在处理接收端更新，请稍候…", "Processing receiver update…"),
        "settings-prepare" => T("正在准备 Windows 串流环境…", "Preparing Windows environment…"),
        "settings-apply-gpu" => T("正在切换渲染显卡并验证实体主屏…", "Applying render GPU and checking the physical primary…"),
        "settings-pair-video" => T("正在执行视频配对…", "Pairing video stream…"),
        "settings-network" => T("正在配置防火墙规则…", "Configuring firewall rules…"),
        _ => T("正在应用设置…", "Applying settings…")
    };

    async Task SettingsAsync(string action, string? address = null, string? fingerprint = null, string? name = null, bool? value = null, int? number = null, string? expectedGpu = null)
    {
        if (windowsSession is not { } session) return;
        if (settingsPage is not null) settingsPage.IsEnabled = false;
        if (settingsDone is not null) { settingsDone.IsEnabled = false; settingsDone.Content = T("处理中…", "Working…"); }
        if (action != "settings-read") settingsStatus.Text = SettingsProgressText(action);
        try
        {
            var reply = await session.SendAsync(new DesktopCommand(action, address, fingerprint, Value: value, Name: name, Number: number, ExpectedGpu: expectedGpu));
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
            if (action == "settings-apply-gpu" && error is DesktopCommandException)
            {
                try
                {
                    var refreshed = await session.SendAsync(new DesktopCommand("settings-read"));
                    if (refreshed.Settings != null) desktopSettings = refreshed.Settings;
                    ApplyDashboardReply(refreshed);
                }
                catch (Exception) { /* Keep the original maintenance error visible. */ }
            }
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
