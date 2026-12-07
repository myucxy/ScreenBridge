using System.Diagnostics;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    UpdateService _updates = null!;
    ReleaseInfo? _latestRelease;
    PendingClientUpdate? _pendingClientUpdate;
    EventWaitHandle? _exitUpdateGate;
    bool _windowsShuttingDown;
    bool _updateBusy;
    string? _clientUpdateProgress;
    string? _receiverUpdateProgress;

    RoundedButton? _openSettingsButton;
    RoundedButton? _updateSettingsTab;
    RoundedLabel _clientVersionBadge = null!;
    Label _clientUpdateStatus = null!;
    RoundedButton _checkUpdatesBtn = null!;
    RoundedButton _downloadClientUpdateBtn = null!;
    RoundedButton _restartClientUpdateBtn = null!;
    RoundedButton _applyOnExitClientBtn = null!;
    RoundedButton _releaseNotesBtn = null!;
    PlanSwitch _autoCheckSwitch = null!;
    PlanSwitch _prereleaseSwitch = null!;
    PlanSwitch _startupAlwaysSwitch = null!;
    RoundedButton _desktopShortcutBtn = null!;
    RoundedButton _startMenuShortcutBtn = null!;
    Label _installPathLabel = null!;

    RoundedCard _receiverUpdateCard = null!;
    RoundedLabel _receiverVersionBadge = null!;
    Label _receiverUpdateStatus = null!;
    RoundedButton _stageReceiverBootBtn = null!;
    RoundedButton _upgradeReceiverNowBtn = null!;
    RoundedButton _uploadLocalDebBtn = null!;
    RoundedButton _applyStagedReceiverBtn = null!;
    RoundedButton _cancelStagedReceiverBtn = null!;

    internal EventWaitHandle? TakeExitUpdateGate()
    {
        if (_windowsShuttingDown)
        {
            _exitUpdateGate?.Dispose();
            _exitUpdateGate = null;
            return null;
        }
        if (_exitUpdateGate is not null)
        {
            var gate = _exitUpdateGate;
            _exitUpdateGate = null;
            return gate;
        }
        var pending = _updates.ReadPendingClientUpdate();
        if (pending is { ApplyOnExit: true })
        {
            try
            {
                SelfUpdateManager.VerifyPendingBeforeLaunchAsync(_settingsFolder, pending).GetAwaiter().GetResult();
                return SelfUpdateManager.LaunchStagedUpdater(pending, relaunch: false);
            }
            catch { return null; }
        }
        return null;
    }

    RoundedCard BuildClientUpdateCard()
    {
        var card = new RoundedCard
        {
            Name = "ClientUpdateCard",
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            Padding = new Padding(18, 14, 18, 16),
            Margin = new Padding(0, 12, 0, 0)
        };
        card.ColumnStyles.Add(new(SizeType.Percent, 100));

        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 6) };
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        var title = SectionTitle("软件更新", "Software updates");
        title.Margin = new Padding(0, 2, 0, 0);
        _clientVersionBadge = new RoundedLabel
        {
            Name = "ClientVersionBadge",
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(10, 4, 10, 4),
            Margin = Padding.Empty,
            Anchor = AnchorStyles.Right,
            Text = $"v{UpdateVersion.CurrentWindowsVersion()}"
        };
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(_clientVersionBadge, 1, 0);
        card.Controls.Add(header, 0, 0);

        _clientUpdateStatus = new Label { Tag = "SettingsHint", AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
        card.Controls.Add(_clientUpdateStatus, 0, 1);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 0, 0, 2) };
        RoundedButton MakeBtn(string name, string zh, string en, Func<Task> handler)
        {
            var btn = new RoundedButton { Name = name, AutoSize = true, Margin = new Padding(0, 0, 8, 6), MinimumSize = new Size(0, 32) };
            Bind(btn, zh, en);
            btn.Click += async (_, _) => await RunUpdateActionAsync(handler);
            return btn;
        }
        _checkUpdatesBtn = MakeBtn("CheckUpdatesButton", "检查更新", "Check for updates", () => CheckForUpdatesAsync(forceNetwork: true, silent: false));
        _downloadClientUpdateBtn = MakeBtn("DownloadClientUpdateButton", "下载更新", "Download update", DownloadClientUpdateAsync);
        _restartClientUpdateBtn = MakeBtn("RestartClientUpdateButton", "立即重启并更新", "Restart and update", RestartToApplyClientUpdateAsync);
        _restartClientUpdateBtn.Selected = true;
        _applyOnExitClientBtn = MakeBtn("ApplyOnExitClientButton", "退出时自动更新", "Update on exit", ToggleApplyClientUpdateOnExitAsync);
        _releaseNotesBtn = MakeBtn("ReleaseNotesButton", "更新说明", "Release notes", ShowReleaseNotesAsync);
        actions.Controls.AddRange([_checkUpdatesBtn, _downloadClientUpdateBtn, _restartClientUpdateBtn, _applyOnExitClientBtn, _releaseNotesBtn]);
        card.Controls.Add(actions, 0, 2);

        card.Controls.Add(SettingsDivider(), 0, 3);

        var prefs = _updates.ReadPreferences();
        _autoCheckSwitch = new PlanSwitch { Name = "AutoCheckUpdatesSwitch", Dock = DockStyle.Top, Checked = prefs.AutoCheckUpdates, MinimumSize = new Size(0, 32), Margin = new Padding(0, 2, 0, 2) };
        Bind(_autoCheckSwitch, "启动时自动检查新版本", "Check for updates on startup");
        _autoCheckSwitch.CheckedChanged += (_, _) =>
        {
            var current = _updates.ReadPreferences();
            _updates.SavePreferences(current with { AutoCheckUpdates = _autoCheckSwitch.Checked });
        };
        card.Controls.Add(_autoCheckSwitch, 0, 4);

        _prereleaseSwitch = new PlanSwitch { Name = "IncludePrereleasesSwitch", Dock = DockStyle.Top, Checked = prefs.IncludePrereleases, MinimumSize = new Size(0, 32), Margin = new Padding(0, 2, 0, 0) };
        Bind(_prereleaseSwitch, "包含预发布测试版（Pre-release）", "Include pre-release builds");
        _prereleaseSwitch.CheckedChanged += async (_, _) =>
        {
            var current = _updates.ReadPreferences();
            _updates.SavePreferences(current with { IncludePrereleases = _prereleaseSwitch.Checked });
            if (!_updateBusy) await RunUpdateActionAsync(() => CheckForUpdatesAsync(forceNetwork: false, silent: true));
        };
        card.Controls.Add(_prereleaseSwitch, 0, 5);

        card.SizeChanged += (_, _) =>
            _clientUpdateStatus.MaximumSize = new Size(Math.Max(1, card.ClientSize.Width - card.Padding.Horizontal), 0);
        return card;
    }

    RoundedCard BuildDesktopIntegrationCard()
    {
        var card = new RoundedCard
        {
            Name = "DesktopIntegrationCard",
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            Padding = new Padding(18, 14, 18, 16),
            Margin = new Padding(0, 12, 0, 0)
        };
        card.ColumnStyles.Add(new(SizeType.Percent, 100));

        card.Controls.Add(SectionTitle("启动与快捷方式", "Startup and shortcuts"), 0, 0);

        _startupAlwaysSwitch = new PlanSwitch
        {
            Name = "StartupAlwaysSwitch",
            Dock = DockStyle.Top,
            Checked = DesktopIntegration.ReadStartupAlways(_settingsFolder),
            MinimumSize = new Size(0, 32),
            Margin = new Padding(0, 2, 0, 6)
        };
        Bind(_startupAlwaysSwitch, "登录 Windows 时自动启动（静默进托盘）", "Start at Windows sign-in (minimized to tray)");
        _startupAlwaysSwitch.CheckedChanged += (_, _) =>
        {
            try
            {
                DesktopIntegration.SaveStartupAlways(_settingsFolder, _startupAlwaysSwitch.Checked);
                SyncStartup();
                _settingsStatus.Text = _startupAlwaysSwitch.Checked
                    ? Text("已启用开机自动启动（登录 Windows 后静默驻留托盘）。", "Enabled Windows sign-in auto-start (minimized to tray).")
                    : Text("已关闭开机自动启动。", "Disabled Windows sign-in auto-start.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _settingsStatus.Text = Text("无法更新开机自启动设置。", "Could not update startup preference.");
            }
        };
        card.Controls.Add(_startupAlwaysSwitch, 0, 1);

        var shortcuts = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 2, 0, 4) };
        _desktopShortcutBtn = new RoundedButton { Name = "DesktopShortcutButton", AutoSize = true, Margin = new Padding(0, 0, 8, 6), MinimumSize = new Size(0, 32) };
        _desktopShortcutBtn.Click += (_, _) => ToggleDesktopShortcut();
        _startMenuShortcutBtn = new RoundedButton { Name = "StartMenuShortcutButton", AutoSize = true, Margin = new Padding(0, 0, 8, 6), MinimumSize = new Size(0, 32) };
        _startMenuShortcutBtn.Click += (_, _) => ToggleStartMenuShortcut();
        shortcuts.Controls.AddRange([_desktopShortcutBtn, _startMenuShortcutBtn]);
        card.Controls.Add(shortcuts, 0, 2);

        card.Controls.Add(SettingsDivider(), 0, 3);
        _installPathLabel = new Label { Tag = "SettingsHint", AutoSize = true, Margin = Padding.Empty };
        card.Controls.Add(_installPathLabel, 0, 4);

        card.SizeChanged += (_, _) =>
            _installPathLabel.MaximumSize = new Size(Math.Max(1, card.ClientSize.Width - card.Padding.Horizontal), 0);
        return card;
    }

    void RefreshDesktopIntegrationUi()
    {
        if (IsDisposed || _desktopShortcutBtn is null) return;
        var hasDesktop = DesktopIntegration.HasDesktopShortcut();
        var hasStart = DesktopIntegration.HasStartMenuShortcut();
        _desktopShortcutBtn.Text = hasDesktop
            ? Text("移除桌面快捷方式", "Remove desktop shortcut")
            : Text("创建桌面快捷方式", "Create desktop shortcut");
        _desktopShortcutBtn.Selected = hasDesktop;
        _startMenuShortcutBtn.Text = hasStart
            ? Text("移除开始菜单快捷方式", "Remove Start Menu shortcut")
            : Text("创建开始菜单快捷方式", "Create Start Menu shortcut");
        _startMenuShortcutBtn.Selected = hasStart;
        var installDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
        _installPathLabel.Text = Text($"当前程序位置：{installDir}", $"Current location: {installDir}");
    }

    void ToggleDesktopShortcut()
    {
        try
        {
            if (DesktopIntegration.HasDesktopShortcut())
            {
                DesktopIntegration.RemoveShortcut(DesktopIntegration.DesktopShortcutPath());
                _settingsStatus.Text = Text("已移除桌面快捷方式。", "Removed desktop shortcut.");
            }
            else if (Environment.ProcessPath is { } exe)
            {
                DesktopIntegration.CreateShortcut(DesktopIntegration.DesktopShortcutPath(), exe, "ScreenBridge · 屏桥局域网扩展屏");
                _settingsStatus.Text = Text("已创建桌面快捷方式。", "Created desktop shortcut.");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            _settingsStatus.Text = Text("无法修改桌面快捷方式。", "Could not update desktop shortcut.");
        }
        RefreshDesktopIntegrationUi();
    }

    void ToggleStartMenuShortcut()
    {
        try
        {
            if (DesktopIntegration.HasStartMenuShortcut())
            {
                DesktopIntegration.RemoveAllStartMenuShortcuts();
                _settingsStatus.Text = Text("已移除开始菜单快捷方式。", "Removed Start Menu shortcut.");
            }
            else if (Environment.ProcessPath is { } exe)
            {
                DesktopIntegration.CreateShortcut(DesktopIntegration.StartMenuShortcutPath(), exe, "ScreenBridge · 屏桥局域网扩展屏");
                _settingsStatus.Text = Text("已创建开始菜单快捷方式。", "Created Start Menu shortcut.");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            _settingsStatus.Text = Text("无法修改开始菜单快捷方式。", "Could not update Start Menu shortcut.");
        }
        RefreshDesktopIntegrationUi();
    }

    RoundedCard BuildReceiverUpdateCard()
    {
        _receiverUpdateCard = new RoundedCard
        {
            Name = "ReceiverUpdateCard",
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        _receiverUpdateCard.ColumnStyles.Add(new(SizeType.Percent, 100));

        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 6) };
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        var title = SectionTitle("接收端更新", "Receiver update");
        title.Margin = new Padding(0, 2, 0, 0);
        _receiverVersionBadge = new RoundedLabel
        {
            Name = "ReceiverVersionBadge",
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(10, 4, 10, 4),
            Margin = Padding.Empty,
            Anchor = AnchorStyles.Right
        };
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(_receiverVersionBadge, 1, 0);
        _receiverUpdateCard.Controls.Add(header, 0, 0);

        _receiverUpdateStatus = new Label { Tag = "SettingsHint", AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        _receiverUpdateCard.Controls.Add(_receiverUpdateStatus, 0, 1);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = Padding.Empty };
        RoundedButton MakeBtn(string name, string zh, string en, Func<Task> handler)
        {
            var btn = new RoundedButton { Name = name, AutoSize = true, Margin = new Padding(0, 0, 8, 6), MinimumSize = new Size(0, 32) };
            Bind(btn, zh, en);
            btn.Click += async (_, _) => await RunUpdateActionAsync(handler);
            _receiverSettings.Add(btn);
            return btn;
        }
        _stageReceiverBootBtn = MakeBtn("StageReceiverBootButton", "下载并下次重启升级", "Stage for next reboot", () => StageReceiverFromReleaseAsync(applyNow: false));
        _upgradeReceiverNowBtn = MakeBtn("UpgradeReceiverNowButton", "下载并立即升级", "Update receiver now", () => StageReceiverFromReleaseAsync(applyNow: true));
        _uploadLocalDebBtn = MakeBtn("UploadLocalDebButton", "上传本地 .deb…", "Upload local .deb…", UploadLocalDebAsync);
        _applyStagedReceiverBtn = MakeBtn("ApplyStagedReceiverButton", "立即安装已暂存版本", "Install staged now", ApplyExistingStagedReceiverAsync);
        _cancelStagedReceiverBtn = MakeBtn("CancelStagedReceiverButton", "取消暂存", "Cancel staged", CancelStagedReceiverAsync);
        actions.Controls.AddRange([_stageReceiverBootBtn, _upgradeReceiverNowBtn, _uploadLocalDebBtn, _applyStagedReceiverBtn, _cancelStagedReceiverBtn]);
        _receiverUpdateCard.Controls.Add(actions, 0, 2);

        _receiverUpdateCard.SizeChanged += (_, _) =>
            _receiverUpdateStatus.MaximumSize = new Size(Math.Max(1, _receiverUpdateCard.ClientSize.Width - _receiverUpdateCard.Padding.Horizontal), 0);
        return _receiverUpdateCard;
    }

    async Task RunUpdateActionAsync(Func<Task> action)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        RefreshUpdateUi();
        try
        {
            await action();
        }
        catch (BoxRequestException error)
        {
            if (IsDisposed) return;
            var msg = TranslateUpdateError(error.Code);
            _settingsStatus.Text = msg;
            SetStatus(() => msg);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            if (IsDisposed) return;
            var msg = Text("已取消系统权限授权，未执行替换。", "Elevation was canceled; update was not applied.");
            _settingsStatus.Text = msg;
            SetStatus(() => msg);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            if (IsDisposed) return;
            var msg = error.Message;
            _settingsStatus.Text = msg;
            SetStatus(() => msg);
        }
        finally
        {
            _updateBusy = false;
            _clientUpdateProgress = null;
            _receiverUpdateProgress = null;
            if (!IsDisposed) RefreshUpdateUi(reloadPending: true);
        }
    }

    static string TranslateUpdateError(string code) => code switch
    {
        "UPDATE_SIGNATURE_INVALID" => Text("更新包 Ed25519 签名校验失败，已拒绝安装。", "Ed25519 signature verification failed. Update rejected."),
        "UPDATE_CHECKSUM_MISMATCH" => Text("更新包 SHA-256 校验不匹配，请重试。", "SHA-256 checksum mismatch. Please try again."),
        "UPDATE_DOWNGRADE_BLOCKED" => Text("接收端已阻止降级安装旧版本。", "Receiver blocked downgrading to an older version."),
        "UPDATE_UNSUPPORTED" => Text("当前接收端版本尚未部署远程升级服务，请先在接收端执行一次 sudo apt install 完成首次升级。", "This receiver version does not yet support remote upgrades. Run sudo apt install once on the receiver first."),
        "UPDATE_IN_PROGRESS" => Text("接收端正在升级中，请稍候。", "Receiver upgrade is already in progress."),
        "RECEIVER_IN_USE" => Text("另一台电脑正在使用该接收端，无法立即升级（仍可选择下次重启自动升级）。", "Another computer is using this receiver. Immediate upgrade is blocked (staging for next reboot is still allowed)."),
        "NO_STAGED_UPDATE" => Text("接收端当前没有待安装的暂存更新包。", "No staged update package exists on the receiver."),
        "UPDATE_DOWNLOAD_UNAVAILABLE" => Text("接收端无法访问 GitHub Release。", "Receiver cannot reach GitHub Releases."),
        _ => code
    };

    void ScheduleStartupUpdateCheck()
    {
        SelfUpdateManager.CleanupBackupAfterBoot();
        _pendingClientUpdate = _updates.ReadPendingClientUpdate();
        var resumeAddr = _updates.ConsumeResumeAfterUpdate();
        if (resumeAddr is not null && _pairedReceivers.ContainsKey(resumeAddr))
        {
            SelectReceiver(resumeAddr);
            _ = Act(DashboardConnect, userAction: false);
        }
        var prefs = _updates.ReadPreferences();
        if (!prefs.AutoCheckUpdates)
        {
            RefreshUpdateUi();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                if (IsDisposed || !IsHandleCreated) return;
                var latest = await _updates.CheckLatestReleaseAsync(prefs.IncludePrereleases, forceNetwork: false).ConfigureAwait(false);
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    _latestRelease = latest;
                    RefreshUpdateUi();
                });
            }
            catch { }
        });
    }

    async Task CheckForUpdatesAsync(bool forceNetwork, bool silent)
    {
        var prefs = _updates.ReadPreferences();
        try
        {
            _clientUpdateProgress = Text("正在检查 GitHub Release…", "Checking GitHub Releases…");
            RefreshUpdateUi();
            var latest = await _updates.CheckLatestReleaseAsync(prefs.IncludePrereleases, forceNetwork);
            _latestRelease = latest;
            _pendingClientUpdate = _updates.ReadPendingClientUpdate();
            if (_client is not null)
            {
                try { _receiverInfo[_client.Address.ToString()] = await _client.Info(); }
                catch { }
            }
            if (!silent && latest is null)
                _settingsStatus.Text = Text("未在 GitHub Releases 找到符合当前通道的发布版本。", "No matching releases were found on GitHub.");
        }
        catch (Exception error) when (silent && error is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Silent startup checks never interrupt offline LAN users.
        }
        finally
        {
            _clientUpdateProgress = null;
            if (!IsDisposed) RefreshUpdateUi(reloadPending: true);
        }
    }

    bool HasNewerClientRelease() =>
        _latestRelease?.WindowsAsset is not null &&
        UpdateVersion.CompareSemVer(_latestRelease.CleanVersion, UpdateVersion.CurrentWindowsVersion()) > 0;

    bool HasNewerReceiverRelease(BoxInfo? info) =>
        info is not null &&
        _latestRelease?.ReceiverDebVersion is { } debVer &&
        !string.IsNullOrWhiteSpace(info.Version) &&
        UpdateVersion.CompareDebian(debVer, info.Version) > 0;

    void RefreshUpdateUi(bool reloadPending = false)
    {
        if (IsDisposed || _clientVersionBadge is null) return;
        if (reloadPending) _pendingClientUpdate = _updates.ReadPendingClientUpdate();
        var currentWin = UpdateVersion.CurrentWindowsVersion();
        var winUpdateAvail = HasNewerClientRelease();
        var info = _client is null ? null : _receiverInfo.GetValueOrDefault(_client.Address.ToString());
        var recvUpdateAvail = HasNewerReceiverRelease(info);

        if (_openSettingsButton is not null)
        {
            var hasAny = _pendingClientUpdate is not null || winUpdateAvail || recvUpdateAvail;
            _openSettingsButton.Text = hasAny
                ? Text("设置 · 有更新", "Settings · Update")
                : Text("设置", "Settings");
            if (_updateSettingsTab is not null)
            {
                _updateSettingsTab.Text = hasAny
                    ? Text("软件更新 · 有新版本", "Updates · New")
                    : Text("软件更新", "Updates");
            }
        }

        // Client update card
        if (_pendingClientUpdate is { } pending)
        {
            _clientVersionBadge.Text = Text($"已就绪 v{pending.Version}", $"Ready v{pending.Version}");
            if (!SystemInformation.HighContrast)
            {
                _clientVersionBadge.FillColor = ScreenBridgeTheme.LiveFill;
                _clientVersionBadge.ForeColor = ScreenBridgeTheme.LiveInk;
            }
            _clientUpdateStatus.Text = pending.ApplyOnExit
                ? Text($"新版本 v{pending.Version} 已通过签名校验，将在您退出屏桥时自动更新，也可点击下方立即重启更新。", $"v{pending.Version} is verified and will install when you exit ScreenBridge, or restart now.")
                : Text($"新版本 v{pending.Version} 已下载并通过 Ed25519 签名校验。是否立即重启升级由您决定。", $"v{pending.Version} is downloaded and Ed25519-verified. Choose when to restart and install.");
        }
        else if (_clientUpdateProgress is not null)
        {
            _clientVersionBadge.Text = $"v{currentWin}";
            _clientUpdateStatus.Text = _clientUpdateProgress;
        }
        else if (winUpdateAvail && _latestRelease is { } rel)
        {
            _clientVersionBadge.Text = Text($"可升级 v{rel.CleanVersion}", $"Update v{rel.CleanVersion}");
            if (!SystemInformation.HighContrast)
            {
                _clientVersionBadge.FillColor = ScreenBridgeTheme.LiveFill;
                _clientVersionBadge.ForeColor = ScreenBridgeTheme.LiveInk;
            }
            _clientUpdateStatus.Text = Text(
                $"当前版本 v{currentWin}，检测到新版 v{rel.CleanVersion}（{(rel.Prerelease ? "预发布" : "正式版")}）。",
                $"Current v{currentWin}. New version v{rel.CleanVersion} ({(rel.Prerelease ? "pre-release" : "stable")}) is available.");
        }
        else
        {
            _clientVersionBadge.Text = $"v{currentWin}";
            if (!SystemInformation.HighContrast)
            {
                _clientVersionBadge.FillColor = ScreenBridgeTheme.NeutralFill;
                _clientVersionBadge.ForeColor = ScreenBridgeTheme.SecondaryInk;
            }
            _clientUpdateStatus.Text = _latestRelease is null
                ? Text($"当前版本 v{currentWin}。点击「检查更新」查看 GitHub Releases。", $"Current version v{currentWin}. Click Check for updates to query GitHub Releases.")
                : Text($"当前版本 v{currentWin} 已是所选通道最新版本。", $"Current version v{currentWin} is up to date.");
        }

        _checkUpdatesBtn.Enabled = !_updateBusy;
        _downloadClientUpdateBtn.Visible = _pendingClientUpdate is null && winUpdateAvail;
        _downloadClientUpdateBtn.Enabled = !_updateBusy;
        _restartClientUpdateBtn.Visible = _pendingClientUpdate is not null;
        _restartClientUpdateBtn.Enabled = !_updateBusy;
        _applyOnExitClientBtn.Visible = _pendingClientUpdate is not null;
        _applyOnExitClientBtn.Enabled = !_updateBusy;
        _applyOnExitClientBtn.Selected = _pendingClientUpdate?.ApplyOnExit == true;
        _releaseNotesBtn.Visible = _latestRelease is not null;
        _releaseNotesBtn.Enabled = !_updateBusy;
        _autoCheckSwitch.Enabled = !_updateBusy;
        _prereleaseSwitch.Enabled = !_updateBusy;

        // Receiver update card
        var hasClient = _client is not null;
        var staged = info?.StagedUpdate;
        var supported = info?.UpdateSupported == true;
        if (!hasClient)
        {
            _receiverVersionBadge.Text = Text("未选择接收端", "No receiver");
            if (!SystemInformation.HighContrast)
            {
                _receiverVersionBadge.FillColor = ScreenBridgeTheme.NeutralFill;
                _receiverVersionBadge.ForeColor = ScreenBridgeTheme.Muted;
            }
            _receiverUpdateStatus.Text = Text("选择已配对的接收端后可管理接收端版本升级。", "Select a paired receiver to manage receiver updates.");
        }
        else
        {
            var curVer = string.IsNullOrWhiteSpace(info?.Version) ? Text("旧版（未知）", "Legacy") : info!.Version!;
            _receiverVersionBadge.Text = staged is not null
                ? Text($"{curVer} → {staged.Version}", $"{curVer} → {staged.Version}")
                : curVer;
            if (!SystemInformation.HighContrast)
            {
                var highlight = staged is not null || recvUpdateAvail;
                _receiverVersionBadge.FillColor = highlight ? ScreenBridgeTheme.LiveFill : ScreenBridgeTheme.NeutralFill;
                _receiverVersionBadge.ForeColor = highlight ? ScreenBridgeTheme.LiveInk : ScreenBridgeTheme.SecondaryInk;
            }
            if (_receiverUpdateProgress is not null)
            {
                _receiverUpdateStatus.Text = _receiverUpdateProgress;
            }
            else if (info?.Updating == true)
            {
                _receiverUpdateStatus.Text = Text("接收端正在安装更新并重载会话…", "Receiver is installing an update and reloading its session…");
            }
            else if (staged is not null)
            {
                _receiverUpdateStatus.Text = Text(
                    $"已暂存新版本 {staged.Version}，将在接收端下次重启时自动升级；也可点击立即安装。",
                    $"Update {staged.Version} is staged and will install automatically on next reboot, or install now.");
            }
            else if (!supported)
            {
                _receiverUpdateStatus.Text = Text(
                    "当前接收端版本尚未启用免 SSH 远程升级，请先在接收端执行一次 sudo apt install 升级至支持远程升级的新版。",
                    "This receiver does not support remote upgrades yet. Install a newer .deb once with sudo apt install on the receiver.");
            }
            else if (recvUpdateAvail && _latestRelease?.ReceiverDebVersion is { } newDebVer)
            {
                _receiverUpdateStatus.Text = Text(
                    $"检测到接收端新版 {newDebVer}。优先由接收端直连下载，若无法联网将自动由本机下载并上传。",
                    $"Receiver update {newDebVer} is available. The receiver downloads directly when online, or falls back to Windows upload.");
            }
            else
            {
                var lastNote = info?.LastUpdate is { Status: "failed" } failed
                    ? Text($"（上次升级失败：{TranslateUpdateError(failed.Error ?? "FAILED")}）", $" (Last update failed: {TranslateUpdateError(failed.Error ?? "FAILED")})")
                    : "";
                _receiverUpdateStatus.Text = Text(
                    $"接收端当前版本 {curVer}。支持从 Release 推送或上传本地已签名 .deb。{lastNote}",
                    $"Receiver version {curVer}. Supports Release push or signed local .deb upload.{lastNote}");
            }
        }

        var canOperateReceiver = hasClient && supported && !_updateBusy && info?.Updating != true;
        var hasReleaseDeb = _latestRelease?.ReceiverAsset is not null;
        _stageReceiverBootBtn.Visible = hasReleaseDeb;
        _stageReceiverBootBtn.Enabled = canOperateReceiver;
        _upgradeReceiverNowBtn.Visible = hasReleaseDeb;
        _upgradeReceiverNowBtn.Enabled = canOperateReceiver;
        _uploadLocalDebBtn.Enabled = canOperateReceiver;
        _applyStagedReceiverBtn.Visible = staged is not null;
        _applyStagedReceiverBtn.Enabled = canOperateReceiver;
        _cancelStagedReceiverBtn.Visible = staged is not null;
        _cancelStagedReceiverBtn.Enabled = canOperateReceiver;
        RefreshDesktopIntegrationUi();
    }

    async Task DownloadClientUpdateAsync()
    {
        if (_latestRelease is not { WindowsAsset: { } asset } rel) return;
        var progress = new Progress<int>(p =>
        {
            _clientUpdateProgress = Text($"正在下载并校验 v{rel.CleanVersion}… {p}%", $"Downloading and verifying v{rel.CleanVersion}… {p}%");
            RefreshUpdateUi();
        });
        var downloaded = await _updates.DownloadAndVerifyAssetAsync(rel, asset, _updates.PendingDir, progress, CancellationToken.None);
        var sumsPath = Path.Combine(_updates.PendingDir, "SHA256SUMS.txt");
        var sigPath = Path.Combine(_updates.PendingDir, "SHA256SUMS.txt.sig");
        await File.WriteAllBytesAsync(sumsPath, downloaded.SumsBytes);
        await File.WriteAllBytesAsync(sigPath, downloaded.SigBytes);
        var bundledNotice = SetupPayload.Bundled && new FileInfo(downloaded.FilePath).Length < 70L * 1024 * 1024;
        var pending = new PendingClientUpdate(rel.CleanVersion, downloaded.AssetName, downloaded.FilePath, downloaded.Sha256, sumsPath, sigPath, ApplyOnExit: false, BundledDowngradeNotice: bundledNotice);
        _updates.SavePendingClientUpdate(pending);
        _pendingClientUpdate = pending;
        _settingsStatus.Text = bundledNotice
            ? Text($"已下载 v{rel.CleanVersion}（公开版不含离线驱动包，已有 Sunshine 仍可继续使用）。请自行选择何时重启更新。",
                   $"Downloaded v{rel.CleanVersion} (public package omits offline driver bundle; existing Sunshine stays intact). Choose when to restart.")
            : Text($"已下载并校验 v{rel.CleanVersion}，请选择「立即重启并更新」或「退出时自动更新」。",
                   $"Downloaded and verified v{rel.CleanVersion}. Choose Restart and update or Update on exit.");
        RefreshUpdateUi();
    }

    Task ToggleApplyClientUpdateOnExitAsync()
    {
        if (_pendingClientUpdate is not { } pending) return Task.CompletedTask;
        var updated = pending with { ApplyOnExit = !pending.ApplyOnExit };
        _updates.SavePendingClientUpdate(updated);
        _pendingClientUpdate = updated;
        _settingsStatus.Text = updated.ApplyOnExit
            ? Text("已设为退出屏桥时自动完成更新。", "Scheduled to install when ScreenBridge exits.")
            : Text("已取消退出时自动更新。", "Canceled update on exit.");
        RefreshUpdateUi();
        return Task.CompletedTask;
    }

    async Task RestartToApplyClientUpdateAsync()
    {
        if (_pendingClientUpdate is not { } pending) return;
        var activeAddress = _pairedReceivers.Keys.FirstOrDefault(addr =>
            (_outputControllers.TryGetValue(addr, out var ctrl) && ctrl.Requested) ||
            (_client?.Address.ToString() == addr && _desiredConnection));
        var msg = activeAddress is not null
            ? Text($"确定立即重启屏桥并更新至 v{pending.Version}？\n当前投屏将短暂断开，新版本启动后自动恢复原投屏连接。",
                   $"Restart ScreenBridge now to install v{pending.Version}?\nActive streams will pause briefly and reconnect automatically after restart.")
            : Text($"确定立即重启屏桥并更新至 v{pending.Version}？", $"Restart ScreenBridge now to install v{pending.Version}?");
        if (pending.BundledDowngradeNotice)
        {
            msg += Text("\n\n提示：当前安装的是离线一体包，GitHub 公开版不含离线驱动载荷（本机已解压的采集组件会保留）。",
                        "\n\nNote: This installation is an offline all-in-one bundle; the public GitHub package omits offline driver assets (existing capture files stay intact).");
        }
        if (MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this, msg, Text("立即重启并更新", "Restart and update"),
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        await SelfUpdateManager.VerifyPendingBeforeLaunchAsync(_settingsFolder, pending);
        if (activeAddress is not null)
        {
            _updates.SaveResumeAfterUpdate(activeAddress);
            await Pause();
        }
        _exitUpdateGate = SelfUpdateManager.LaunchStagedUpdater(pending, relaunch: true);
        if (_settingsWindow.Visible) _settingsWindow.Close();
        _tray.Visible = false;
        Application.Exit();
    }

    Task ShowReleaseNotesAsync()
    {
        if (_latestRelease is not { } rel) return Task.CompletedTask;
        var owner = _settingsWindow.Visible ? _settingsWindow : this;
        using var dialog = new Form
        {
            Text = Text($"版本说明 · {rel.TagName}", $"Release notes · {rel.TagName}"),
            Icon = BrandIcon,
            Font = _baseFont ?? Font,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(560, 420),
            MinimumSize = new Size(360, 260),
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false
        };
        dialog.SuspendLayout();
        dialog.HandleCreated += (_, _) => WindowChrome.Apply(dialog);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 2 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = string.IsNullOrWhiteSpace(rel.Body) ? Text("此版本暂无详细更新说明。", "No release notes provided.") : rel.Body.Replace("\r\n", "\n").Replace("\n", Environment.NewLine)
        };
        box.HandleCreated += (_, _) => WindowChrome.ApplyDarkScrollbars(box);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 12, 0, 0) };
        var closeBtn = new RoundedButton { AutoSize = true, Text = Text("关闭", "Close"), DialogResult = DialogResult.Cancel, MinimumSize = new Size(84, 32) };
        var openBtn = new RoundedButton { AutoSize = true, Text = Text("打开 GitHub Release", "Open GitHub Release"), Margin = new Padding(0, 0, 8, 0), MinimumSize = new Size(0, 32) };
        openBtn.Click += (_, _) =>
        {
            if (Uri.TryCreate(rel.HtmlUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        };
        bar.Controls.AddRange([closeBtn, openBtn]);
        layout.Controls.Add(box, 0, 0);
        layout.Controls.Add(bar, 0, 1);
        dialog.Controls.Add(layout);
        dialog.CancelButton = closeBtn;
        ScreenBridgeTheme.Apply(dialog, closeBtn);
        dialog.Shown += (_, _) => WindowChrome.ClampToWorkingArea(dialog, owner, new Size(560, 420), new Size(360, 260), resizeToPreferred: true, clampLocation: true);
        dialog.DpiChanged += (_, _) =>
        {
            WindowChrome.Apply(dialog);
            WindowChrome.ApplyDarkScrollbars(box);
            WindowChrome.ClampToWorkingArea(dialog, dialog, new Size(560, 420), new Size(360, 260), resizeToPreferred: true, clampLocation: false);
        };
        dialog.ResizeEnd += (_, _) => WindowChrome.ClampToWorkingArea(dialog, dialog, new Size(560, 420), new Size(360, 260), resizeToPreferred: true, clampLocation: true);
        dialog.AutoScaleDimensions = new SizeF(96f, 96f);
        dialog.AutoScaleMode = AutoScaleMode.Dpi;
        dialog.ResumeLayout(false);
        dialog.PerformLayout();
        dialog.ShowDialog(owner);
        return Task.CompletedTask;
    }

    async Task StageReceiverFromReleaseAsync(bool applyNow)
    {
        var client = _client;
        if (client is null || _latestRelease is not { ReceiverAsset: { } asset } rel) return;
        var address = client.Address.ToString();
        if (applyNow)
        {
            var confirm = MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
                Text($"将升级接收端 {address} 至 {rel.ReceiverDebVersion}。\n接收端会话将短暂重启约 5 秒；若当前正在投屏，升级完成后将自动按原设置恢复投屏。是否继续？",
                     $"Upgrade receiver {address} to {rel.ReceiverDebVersion}?\nThe receiver session will reload (~5s); active displays will reconnect automatically afterward. Continue?"),
                Text("立即升级接收端", "Update receiver now"),
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (confirm != DialogResult.OK) return;
        }

        // Step 1: Prefer receiver self-downloading directly from GitHub Release.
        var staged = false;
        _receiverUpdateProgress = Text("正在通知接收端联网下载更新包…", "Asking receiver to download update directly…");
        RefreshUpdateUi();
        try
        {
            await client.FetchReceiverUpdate(rel.TagName, asset.Name, rel.ReceiverDebVersion);
            staged = true;
        }
        catch (BoxRequestException error) when (error.Code is "UPDATE_DOWNLOAD_UNAVAILABLE" or "HTTP 503")
        {
            // Expected when the receiver has no Internet / cannot reach GitHub: fall back seamlessly to Windows download + upload.
        }
        catch (OperationCanceledException)
        {
            // Timeout on receiver direct fetch: fall back to Windows download + upload.
        }

        if (!staged)
        {
            var progress = new Progress<int>(p =>
            {
                _receiverUpdateProgress = Text($"接收端无法直连下载，正在由本机下载并校验… {p}%", $"Receiver offline; downloading on Windows… {p}%");
                RefreshUpdateUi();
            });
            var tempFolder = Path.Combine(_updates.PendingDir, "receiver-cache");
            var downloaded = await _updates.DownloadAndVerifyAssetAsync(rel, asset, tempFolder, progress, CancellationToken.None);
            try
            {
                _receiverUpdateProgress = Text($"正在上传更新包至接收端 {address}…", $"Uploading update package to {address}…");
                RefreshUpdateUi();
                await client.StageReceiverUpdate(downloaded.FilePath, downloaded.AssetName, rel.ReceiverDebVersion, downloaded.SumsBytes, downloaded.SigBytes);
            }
            finally
            {
                try { if (File.Exists(downloaded.FilePath)) File.Delete(downloaded.FilePath); } catch { }
            }
        }

        _receiverInfo[address] = await client.Info();
        if (!applyNow)
        {
            if (!IsDisposed)
            {
                _settingsStatus.Text = Text(
                    $"已将 {rel.ReceiverDebVersion} 暂存到接收端，将在下次重启时自动升级。",
                    $"Staged {rel.ReceiverDebVersion} on the receiver. It will install automatically on next reboot.");
                RefreshUpdateUi();
            }
            return;
        }

        await ApplyReceiverUpdateAndRestoreAsync(client);
    }

    async Task UploadLocalDebAsync()
    {
        var client = _client;
        if (client is null) return;
        var address = client.Address.ToString();
        using var open = new OpenFileDialog
        {
            Title = Text("选择已签名的接收端 .deb 安装包", "Select a signed receiver .deb package"),
            Filter = "Debian package (screenbridge-receiver_*_amd64.deb;wyse-3040-receiver_*_amd64.deb)|screenbridge-receiver_*_amd64.deb;wyse-3040-receiver_*_amd64.deb|Debian package (*.deb)|*.deb"
        };
        if (open.ShowDialog(_settingsWindow.Visible ? _settingsWindow : this) != DialogResult.OK) return;
        var debPath = open.FileName;
        var dir = Path.GetDirectoryName(debPath) ?? ".";
        var sumsPath = Path.Combine(dir, "SHA256SUMS.txt");
        var sigPath = Path.Combine(dir, "SHA256SUMS.txt.sig");
        if (!File.Exists(sumsPath) || !File.Exists(sigPath))
        {
            throw new InvalidOperationException(Text(
                "所选 .deb 同目录缺少 SHA256SUMS.txt 或 Ed25519 签名文件 SHA256SUMS.txt.sig，无法通过接收端安全校验。",
                "SHA256SUMS.txt or SHA256SUMS.txt.sig is missing alongside the selected .deb file."));
        }
        var sumsBytes = await File.ReadAllBytesAsync(sumsPath);
        var sigBytes = await File.ReadAllBytesAsync(sigPath);
        var assetName = Path.GetFileName(debPath);
        var debVer = UpdateVersion.ExtractDebVersion(assetName);

        _receiverUpdateProgress = Text($"正在校验并上传 {assetName}…", $"Verifying and uploading {assetName}…");
        RefreshUpdateUi();
        await client.StageReceiverUpdate(debPath, assetName, debVer, sumsBytes, sigBytes);
        _receiverInfo[address] = await client.Info();
        RefreshUpdateUi();

        var choice = MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
            Text($"已上传并校验 {debVer}。\n点击「是」立即升级并重启接收端会话；点击「否」保留为下次重启时自动升级。",
                 $"Uploaded and verified {debVer}.\nClick Yes to install and reload the receiver now, or No to install automatically on next reboot."),
            Text("选择升级时机", "Choose upgrade timing"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (choice == DialogResult.Yes)
            await ApplyReceiverUpdateAndRestoreAsync(client);
        else if (!IsDisposed)
            _settingsStatus.Text = Text($"已暂存 {debVer}，接收端下次重启将自动升级。", $"Staged {debVer} for next reboot.");
    }

    async Task ApplyExistingStagedReceiverAsync()
    {
        var client = _client;
        if (client is null) return;
        var confirm = MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
            Text("立即安装已暂存的接收端更新包？接收端会话将短暂重启约 5 秒；当前投屏将在升级后自动恢复。",
                 "Install the staged receiver update now? The receiver session will reload (~5s); active displays will reconnect automatically."),
            Text("立即安装接收端更新", "Install staged receiver update"),
            MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (confirm != DialogResult.OK) return;
        await ApplyReceiverUpdateAndRestoreAsync(client);
    }

    async Task CancelStagedReceiverAsync()
    {
        var client = _client;
        if (client is null) return;
        await client.CancelStagedReceiverUpdate();
        _receiverInfo[client.Address.ToString()] = await client.Info();
        if (!IsDisposed)
        {
            _settingsStatus.Text = Text("已取消接收端待重启更新。", "Canceled the staged receiver update.");
            RefreshUpdateUi();
        }
    }

    async Task ApplyReceiverUpdateAndRestoreAsync(BoxClient client)
    {
        var address = client.Address.ToString();
        var wasExtending = _desiredConnection || (_outputControllers.TryGetValue(address, out var ctrl) && ctrl.Requested);

        _receiverUpdateProgress = Text("正在触发接收端升级…", "Triggering receiver upgrade…");
        RefreshUpdateUi();
        var apply = await client.ApplyReceiverUpdate();

        // Pause local Windows virtual displays cleanly without wiping the saved display selection.
        if (wasExtending)
        {
            PauseLocalCaptureWithoutClearingSelection(address, client);
        }
        else
        {
            client.ClearLocalLease();
        }

        _receiverUpdateProgress = Text($"正在安装 {apply.Version} 并等待接收端重载上线…", $"Installing {apply.Version} and waiting for receiver to come back…");
        RefreshUpdateUi();

        BoxInfo? latestInfo = null;
        var deadline = Stopwatch.StartNew();
        // Give systemd + dpkg a brief head start before polling.
        await Task.Delay(TimeSpan.FromSeconds(2));
        while (deadline.Elapsed < TimeSpan.FromSeconds(50))
        {
            if (IsDisposed) return;
            try
            {
                var probed = await client.Info();
                var jobMatched = !string.IsNullOrEmpty(apply.JobId)
                    ? string.Equals(probed.LastUpdate?.JobId, apply.JobId, StringComparison.Ordinal)
                    : string.Equals(probed.Version, apply.Version, StringComparison.Ordinal);
                if (!probed.Updating && jobMatched)
                {
                    latestInfo = probed;
                    break;
                }
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                // Expected during the 1–3s session reload window.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
        }

        if (latestInfo is null)
        {
            throw new InvalidOperationException(Text(
                "等待接收端重新上线超时，请稍后点击主界面「刷新」查看升级结果。",
                "Timed out waiting for the receiver to return. Click Refresh on the main screen to check the status."));
        }
        _receiverInfo[address] = latestInfo;
        if (latestInfo.LastUpdate?.Status == "failed")
        {
            throw new InvalidOperationException(Text(
                $"接收端升级失败：{TranslateUpdateError(latestInfo.LastUpdate.Error ?? "FAILED")}",
                $"Receiver upgrade failed: {TranslateUpdateError(latestInfo.LastUpdate.Error ?? "FAILED")}"));
        }

        await RefreshBox();
        if (wasExtending && _client == client)
        {
            _receiverUpdateProgress = Text($"接收端已升级至 {latestInfo.Version ?? apply.Version}，正在按原配置恢复投屏…",
                $"Receiver upgraded to {latestInfo.Version ?? apply.Version}. Restoring previous display streams…");
            RefreshUpdateUi();
            await Act(DashboardConnect, userAction: true);
        }

        var finalVer = latestInfo.Version ?? apply.Version;
        _settingsStatus.Text = wasExtending
            ? Text($"接收端已升级至 {finalVer} 并恢复原投屏连接。", $"Receiver upgraded to {finalVer} and restored displays.")
            : Text($"接收端已成功升级至 {finalVer}。", $"Receiver upgraded to {finalVer}.");
        SetStatus(() => _settingsStatus.Text);
        RefreshUpdateUi();
    }

    void PauseLocalCaptureWithoutClearingSelection(string address, BoxClient client)
    {
        _desiredConnection = false;
        if (_outputControllers.TryGetValue(address, out var controller) && controller.Requested)
        {
            controller.Stop();
        }
        client.ClearLocalLease();
        _capture.Stop();
        ReleaseLegacyDisplay();
    }
}
