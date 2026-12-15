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
    string? _receiverUpdateTargetAddress;
    string? _lastReceiverUpdateListSignature;
    int _updateCheckGeneration;
    Font? _receiverRowBoldFont;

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
    TableLayoutPanel _receiverUpdateRowsPanel = null!;
    RoundedButton _uploadLocalDebBtn = null!;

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
        _downloadClientUpdateBtn = MakeBtn("DownloadClientUpdateButton", "下载更新", "Download update", () => DownloadClientUpdateAsync());
        _downloadClientUpdateBtn.Selected = true;
        _restartClientUpdateBtn = MakeBtn("RestartClientUpdateButton", "立即重启并更新", "Restart and update", () => RestartToApplyClientUpdateAsync());
        _restartClientUpdateBtn.Selected = true;
        _applyOnExitClientBtn = MakeBtn("ApplyOnExitClientButton", "退出时自动更新", "Update on exit", ToggleApplyClientUpdateOnExitAsync);
        _releaseNotesBtn = MakeBtn("ReleaseNotesButton", "更新说明", "Release notes", ShowReleaseNotesAsync);
        actions.Controls.AddRange([_downloadClientUpdateBtn, _restartClientUpdateBtn, _applyOnExitClientBtn, _checkUpdatesBtn, _releaseNotesBtn]);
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
            _updateCheckGeneration++;
            _latestRelease = _updates.ReadCachedLatestRelease(_prereleaseSwitch.Checked);
            RefreshUpdateUi();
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
            else if ((_desktopSession ? DesktopFrontendExecutable : Environment.ProcessPath) is { } exe)
            {
                DesktopIntegration.CreateShortcut(DesktopIntegration.DesktopShortcutPath(), exe, "ScreenBridge · 屏桥局域网扩展屏", _desktopSession ? DesktopFrontendDll : null);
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
            else if ((_desktopSession ? DesktopFrontendExecutable : Environment.ProcessPath) is { } exe)
            {
                DesktopIntegration.CreateShortcut(DesktopIntegration.StartMenuShortcutPath(), exe, "ScreenBridge · 屏桥局域网扩展屏", _desktopSession ? DesktopFrontendDll : null);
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
            Padding = new Padding(16, 12, 16, 14),
            Margin = new Padding(0, 0, 0, 10)
        };
        _receiverUpdateCard.ColumnStyles.Add(new(SizeType.Percent, 100));

        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 6) };
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        var title = SectionTitle("接收端版本与更新", "Receiver versions and updates");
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

        _receiverUpdateRowsPanel = new TableLayoutPanel
        {
            Name = "ReceiverUpdateListPanel",
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _receiverUpdateRowsPanel.ColumnStyles.Add(new(SizeType.Percent, 100));
        _receiverUpdateCard.Controls.Add(_receiverUpdateRowsPanel, 0, 2);

        // Fallback disabled button shown when no receiver is paired (also keeps automation/test discovery stable).
        _uploadLocalDebBtn = new RoundedButton
        {
            Name = "UploadLocalDebButton",
            AutoSize = true,
            Margin = new Padding(0, 4, 8, 2),
            MinimumSize = new Size(0, 32),
            Enabled = false
        };
        Bind(_uploadLocalDebBtn, "上传本地 .deb…", "Upload local .deb…");
        _uploadLocalDebBtn.Click += async (_, _) =>
        {
            if (_client is { } target) await RunUpdateActionAsync(() => UploadLocalDebAsync(target));
        };
        _receiverUpdateCard.Controls.Add(_uploadLocalDebBtn, 0, 3);

        _receiverUpdateCard.SizeChanged += (_, _) =>
        {
            var maxW = Math.Max(1, _receiverUpdateCard.ClientSize.Width - _receiverUpdateCard.Padding.Horizontal);
            _receiverUpdateStatus.MaximumSize = new Size(maxW, 0);
            foreach (var lbl in Children(_receiverUpdateRowsPanel).OfType<Label>().Where(l => l.Tag is "ReceiverRowStatus"))
                lbl.MaximumSize = new Size(Math.Max(1, maxW - 24), 0);
        };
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
            _receiverUpdateTargetAddress = null;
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

    void HydrateCachedRelease()
    {
        if (_latestRelease is not null) return;
        var prefs = _updates.ReadPreferences();
        var cached = _updates.ReadCachedLatestRelease(prefs.IncludePrereleases);
        if (cached is not null) _latestRelease = cached;
    }

    void OnUpdatesTabOpened()
    {
        HydrateCachedRelease();
        RefreshUpdateUi(reloadPending: true);
        if (!_updateBusy && IsHandleCreated && !IsDisposed)
        {
            if (_latestRelease is null)
            {
                _ = RunUpdateActionAsync(() => CheckForUpdatesAsync(forceNetwork: false, silent: true));
            }
            else if (_pairedReceivers.Count > 0)
            {
                // Independently refresh receiver versions so external upgrades never stay stale.
                _ = RefreshAllReceiverInfosForUpdatesAsync();
            }
        }
    }

    async Task RefreshAllReceiverInfosForUpdatesAsync()
    {
        var targets = _pairedReceivers.ToArray();
        if (targets.Length == 0) return;
        await Task.WhenAll(targets.Select(async pair =>
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var info = await pair.Value.Info(deadline.Token);
                _receiverInfo[pair.Key] = info;
            }
            catch { }
        }));
        if (!IsDisposed) RefreshUpdateUi();
    }

    string? _deferredUpdateResumeAddress;

    void ScheduleStartupUpdateCheck(bool deferResume = false)
    {
        SelfUpdateManager.CleanupBackupAfterBoot();
        _pendingClientUpdate = _updates.ReadPendingClientUpdate();
        var resumeAddr = _updates.ConsumeResumeAfterUpdate();
        if (resumeAddr is not null && _pairedReceivers.ContainsKey(resumeAddr))
        {
            if (deferResume) _deferredUpdateResumeAddress = resumeAddr;
            else
            {
                SelectReceiver(resumeAddr);
                _ = Act(() => ApplyUnifiedPlanAsync(_configurationLifetime.Token, allowElevation:false, useDrafts:false), userAction:false);
            }
        }
        var prefs = _updates.ReadPreferences();
        // Hydrate any cached GitHub Release immediately so detected updates show the Download button right away.
        _latestRelease ??= _updates.ReadCachedLatestRelease(prefs.IncludePrereleases);
        RefreshUpdateUi();
        if (!prefs.AutoCheckUpdates)
        {
            return;
        }
        var gen = ++_updateCheckGeneration;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                if (IsDisposed || !IsHandleCreated) return;
                var latestPrefs = _updates.ReadPreferences();
                var latest = await _updates.CheckLatestReleaseAsync(latestPrefs.IncludePrereleases, forceNetwork: false).ConfigureAwait(false);
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(() =>
                {
                    // Guard against overwriting a newer manual check or channel switch.
                    if (gen != _updateCheckGeneration) return;
                    _latestRelease = latest;
                    RefreshUpdateUi();
                });
            }
            catch { }
        });
    }

    async Task CheckForUpdatesAsync(bool forceNetwork, bool silent, CancellationToken cancellation = default)
    {
        var gen = ++_updateCheckGeneration;
        var prefs = _updates.ReadPreferences();
        try
        {
            _clientUpdateProgress = Text("正在检查 GitHub Release…", "Checking GitHub Releases…");
            RefreshUpdateUi();
            var latest = await _updates.CheckLatestReleaseAsync(prefs.IncludePrereleases, forceNetwork, cancellation);
            if (gen == _updateCheckGeneration) _latestRelease = latest;
            _pendingClientUpdate = _updates.ReadPendingClientUpdate();
            await RefreshAllReceiverInfosForUpdatesAsync();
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
        _latestRelease is { WindowsAsset: not null, ChecksumsAsset: not null, SignatureAsset: not null } rel &&
        UpdateVersion.CompareSemVer(rel.CleanVersion, UpdateVersion.CurrentWindowsVersion()) > 0;

    bool HasNewerReceiverRelease(BoxInfo? info)
    {
        if (info is null || _latestRelease is null || string.IsNullOrWhiteSpace(info.Version)) return false;
        if (info.Platform == "windows")
            return !_latestRelease.Prerelease && _latestRelease.WindowsReceiverAsset is not null &&
                UpdateVersion.CompareSemVer(_latestRelease.CleanVersion, UpdateVersion.ReceiverSemVer(info.Platform, info.Version)) > 0;
        if (info.Platform == "android")
            return !_latestRelease.Prerelease && _latestRelease.AndroidReceiverAsset is not null &&
                UpdateVersion.CompareSemVer(_latestRelease.CleanVersion, UpdateVersion.ReceiverSemVer(info.Platform, info.Version)) > 0;
        return _latestRelease.ReceiverDebVersion is { } debVer &&
            _latestRelease.ChecksumsAsset is not null && _latestRelease.SignatureAsset is not null &&
            UpdateVersion.CompareDebian(debVer, info.Version) > 0;
    }

    string? TargetReleaseVersionForReceiver(BoxInfo? info)
    {
        if (_latestRelease is null) return null;
        if (info?.Platform is "windows" or "android") return $"v{_latestRelease.CleanVersion}";
        return _latestRelease.ReceiverDebVersion is { } version ? UpdateVersion.ReceiverVersionLabel("linux",version) : null;
    }

    void OpenLatestReleasePage()
    {
        if (_latestRelease is { HtmlUrl: { Length: > 0 } url } && UpdateService.IsAllowedReleasePageUrl(url))
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    void RefreshUpdateUi(bool reloadPending = false)
    {
        if (IsDisposed || _clientVersionBadge is null) return;
        if (reloadPending) _pendingClientUpdate = _updates.ReadPendingClientUpdate();
        var currentWin = UpdateVersion.CurrentWindowsVersion();
        var winUpdateAvail = HasNewerClientRelease();

        var orderedReceivers = _pairedReceivers.Keys.Order(StringComparer.Ordinal).ToArray();
        var receiverUpdateCount = 0;
        var stagedCount = 0;
        foreach (var addr in orderedReceivers)
        {
            var rInfo = _receiverInfo.GetValueOrDefault(addr);
            if (rInfo?.StagedUpdate is not null) stagedCount++;
            if (!_offlineReceivers.Contains(addr) && !_repairReasons.ContainsKey(addr) && HasNewerReceiverRelease(rInfo))
                receiverUpdateCount++;
        }

        if (_openSettingsButton is not null)
        {
            var hasAny = _pendingClientUpdate is not null || winUpdateAvail || receiverUpdateCount > 0 || stagedCount > 0;
            var settingsText = hasAny
                ? Text("设置 · 有更新", "Settings · Update")
                : Text("设置", "Settings");
            if (_openSettingsButton.Text != settingsText) _openSettingsButton.Text = settingsText;
            if (_updateSettingsTab is not null)
            {
                var tabText = hasAny
                    ? Text("软件更新 · 有新版本", "Updates · New")
                    : Text("软件更新", "Updates");
                if (_updateSettingsTab.Text != tabText) _updateSettingsTab.Text = tabText;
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
                $"当前版本 v{currentWin}，已检测到新版 v{rel.CleanVersion}（{(rel.Prerelease ? "预发布" : "正式版")}），可直接点击下方按钮下载。",
                $"Current v{currentWin}. New version v{rel.CleanVersion} ({(rel.Prerelease ? "pre-release" : "stable")}) is ready to download.");
            _downloadClientUpdateBtn.Text = Text($"下载新版 v{rel.CleanVersion}", $"Download v{rel.CleanVersion}");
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
                ? Text($"当前版本 v{currentWin}。正在自动查询 GitHub Releases，或点击「检查更新」。", $"Current version v{currentWin}. Querying GitHub Releases or click Check for updates.")
                : Text($"当前版本 v{currentWin} 已是所选通道最新版本。", $"Current version v{currentWin} is up to date.");
            _downloadClientUpdateBtn.Text = Text("下载更新", "Download update");
        }

        _checkUpdatesBtn.Enabled = !_updateBusy;
        _downloadClientUpdateBtn.Visible = _pendingClientUpdate is null && winUpdateAvail;
        _downloadClientUpdateBtn.Enabled = !_updateBusy;
        _downloadClientUpdateBtn.Selected = _downloadClientUpdateBtn.Visible;
        _restartClientUpdateBtn.Visible = _pendingClientUpdate is not null;
        _restartClientUpdateBtn.Enabled = !_updateBusy;
        _applyOnExitClientBtn.Visible = _pendingClientUpdate is not null;
        _applyOnExitClientBtn.Enabled = !_updateBusy;
        _applyOnExitClientBtn.Selected = _pendingClientUpdate?.ApplyOnExit == true;
        _releaseNotesBtn.Visible = _latestRelease is not null;
        _releaseNotesBtn.Enabled = !_updateBusy;
        _autoCheckSwitch.Enabled = !_updateBusy;
        _prereleaseSwitch.Enabled = !_updateBusy;

        // Per-receiver update list card
        RefreshReceiverUpdateList(orderedReceivers, receiverUpdateCount, stagedCount);
        RefreshDesktopIntegrationUi();
    }

    void RefreshReceiverUpdateList(string[] orderedReceivers, int receiverUpdateCount, int stagedCount)
    {
        if (orderedReceivers.Length == 0)
        {
            _receiverVersionBadge.Text = Text("未添加接收端", "No receivers");
            if (!SystemInformation.HighContrast)
            {
                _receiverVersionBadge.FillColor = ScreenBridgeTheme.NeutralFill;
                _receiverVersionBadge.ForeColor = ScreenBridgeTheme.Muted;
            }
            _receiverUpdateStatus.Text = Text("添加已配对的接收端后，这里会逐台展示版本检测结果与对应平台的更新方案。", "Add paired receivers to view per-device versions and platform-tailored update options here.");
            _uploadLocalDebBtn.Visible = true;
            _uploadLocalDebBtn.Enabled = false;
            if (_receiverUpdateRowsPanel.Controls.Count > 0)
            {
                var toDispose = _receiverUpdateRowsPanel.Controls.Cast<Control>().ToArray();
                _receiverUpdateRowsPanel.Controls.Clear();
                foreach (var old in toDispose) old.Dispose();
                _receiverUpdateRowsPanel.RowStyles.Clear();
                _receiverUpdateRowsPanel.RowCount = 0;
                _lastReceiverUpdateListSignature = "__empty__";
            }
            return;
        }

        _uploadLocalDebBtn.Visible = false;
        _receiverVersionBadge.Text = receiverUpdateCount > 0
            ? Text($"{receiverUpdateCount} 台可升级", $"{receiverUpdateCount} update{(receiverUpdateCount == 1 ? "" : "s")}")
            : stagedCount > 0
                ? Text($"{stagedCount} 台已暂存", $"{stagedCount} staged")
                : Text($"已配对 {orderedReceivers.Length} 台", $"{orderedReceivers.Length} paired");
        if (!SystemInformation.HighContrast)
        {
            var highlight = receiverUpdateCount > 0 || stagedCount > 0;
            _receiverVersionBadge.FillColor = highlight ? ScreenBridgeTheme.LiveFill : ScreenBridgeTheme.NeutralFill;
            _receiverVersionBadge.ForeColor = highlight ? ScreenBridgeTheme.LiveInk : ScreenBridgeTheme.SecondaryInk;
        }
        _receiverUpdateStatus.Text = Text(
            "按每台接收端的系统平台分别显示当前版本与更新方式：Debian 支持免 SSH 远程升级，Windows / Android 支持端内等待页更新。",
            "Per-receiver versions and tailored upgrade actions: Debian supports SSH-free remote OTA; Windows & Android update from their standby screen.");

        var sig = new System.Text.StringBuilder(256);
        sig.Append(UiLanguage.Current).Append('|').Append(_updateBusy ? '1' : '0').Append('|')
            .Append(_latestRelease?.TagName).Append('|').Append(_latestRelease?.ReceiverDebVersion).Append('|')
            .Append(_receiverUpdateTargetAddress).Append('|').Append(_receiverUpdateProgress);
        foreach (var addr in orderedReceivers)
        {
            var info = _receiverInfo.GetValueOrDefault(addr);
            sig.Append(';').Append(addr).Append('|')
                .Append(_offlineReceivers.Contains(addr) ? 'O' : '1').Append('|')
                .Append(_repairReasons.ContainsKey(addr) ? 'R' : '0').Append('|')
                .Append(info?.Platform).Append('|').Append(info?.Version).Append('|')
                .Append(info?.UpdateSupported).Append('|').Append(info?.Updating).Append('|')
                .Append(info?.StagedUpdate?.Version).Append('|').Append(info?.LastUpdate?.Status).Append('|').Append(info?.LastUpdate?.Error);
        }
        var nextSig = sig.ToString();
        if (string.Equals(nextSig, _lastReceiverUpdateListSignature, StringComparison.Ordinal))
            return;
        _lastReceiverUpdateListSignature = nextSig;

        _receiverUpdateRowsPanel.SuspendLayout();
        try
        {
            var oldControls = _receiverUpdateRowsPanel.Controls.Cast<Control>().ToArray();
            _receiverUpdateRowsPanel.Controls.Clear();
            foreach (var existing in oldControls) existing.Dispose();
            _receiverUpdateRowsPanel.RowStyles.Clear();
            _receiverUpdateRowsPanel.RowCount = orderedReceivers.Length;
            _receiverRowBoldFont ??= new Font(_baseFont ?? Font, FontStyle.Bold);
            var statusMaxW = Math.Max(ScaleWidth(180), _receiverUpdateCard.ClientSize.Width - _receiverUpdateCard.Padding.Horizontal - ScaleWidth(28));

            for (var i = 0; i < orderedReceivers.Length; i++)
            {
                var address = orderedReceivers[i];
                var client = _pairedReceivers[address];
                var info = _receiverInfo.GetValueOrDefault(address);
                var offline = _offlineReceivers.Contains(address);
                var needsRepair = _repairReasons.ContainsKey(address);
                var platformTag = PlatformTagFor(address);
                var isDebian = info?.Platform is not ("windows" or "android");
                var supported = isDebian && info?.UpdateSupported == true;
                var staged = info?.StagedUpdate;
                var newer = !offline && !needsRepair && HasNewerReceiverRelease(info);
                var targetVer = TargetReleaseVersionForReceiver(info);
                var isTargetProgress = string.Equals(_receiverUpdateTargetAddress, address, StringComparison.Ordinal) && _receiverUpdateProgress is not null;

                var rowCard = new RoundedCard
                {
                    Name = $"ReceiverUpdateRow_{address}",
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    ColumnCount = 1,
                    Padding = new Padding(12, 10, 12, 10),
                    Margin = new Padding(0, 0, 0, i == orderedReceivers.Length - 1 ? 0 : 8),
                    CornerRadius = 10,
                    SurfaceColor = ScreenBridgeTheme.DetailFill,
                    OutlineColor = newer || staged is not null ? ScreenBridgeTheme.HeaderBorder : ScreenBridgeTheme.Border
                };
                rowCard.ColumnStyles.Add(new(SizeType.Percent, 100));

                var rowHeader = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 0, 0, 4) };
                rowHeader.ColumnStyles.Add(new(SizeType.Percent, 100));
                rowHeader.ColumnStyles.Add(new(SizeType.AutoSize));

                var hostLabel = new Label
                {
                    AutoSize = true,
                    Font = _receiverRowBoldFont,
                    Text = $"{address}  ·  {platformTag}",
                    Anchor = AnchorStyles.Left,
                    Margin = new Padding(0, 2, 8, 0)
                };

                var curVer = string.IsNullOrWhiteSpace(info?.Version) ? Text("未知版本", "Unknown") : UpdateVersion.ReceiverVersionLabel(info.Platform, info.Version);
                var stagedVer = staged is null ? null : UpdateVersion.ReceiverVersionLabel("linux",staged.Version);
                var badgeText = needsRepair ? Text("需重新配对", "Re-pair needed") :
                    offline ? Text("离线", "Offline") :
                    stagedVer is not null ? $"{curVer} → {stagedVer}" :
                    newer && targetVer is not null ? $"{curVer} → {targetVer}" :
                    curVer;
                var badge = new RoundedLabel
                {
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Padding = new Padding(8, 3, 8, 3),
                    Margin = Padding.Empty,
                    Anchor = AnchorStyles.Right,
                    Text = badgeText
                };
                if (!SystemInformation.HighContrast)
                {
                    hostLabel.ForeColor = ScreenBridgeTheme.Ink;
                    badge.FillColor = needsRepair ? ScreenBridgeTheme.DangerSurface :
                        (staged is not null || newer) ? ScreenBridgeTheme.LiveFill : ScreenBridgeTheme.NeutralFill;
                    badge.ForeColor = needsRepair ? ScreenBridgeTheme.Warning :
                        (staged is not null || newer) ? ScreenBridgeTheme.LiveInk : ScreenBridgeTheme.SecondaryInk;
                }
                rowHeader.Controls.Add(hostLabel, 0, 0);
                rowHeader.Controls.Add(badge, 1, 0);
                rowCard.Controls.Add(rowHeader, 0, 0);

                string statusMsg;
                if (isTargetProgress)
                {
                    statusMsg = _receiverUpdateProgress!;
                }
                else if (needsRepair)
                {
                    statusMsg = Text("此接收端需要重新配对后才能读取版本与执行更新。", "Re-pair this receiver to read its version and manage updates.");
                }
                else if (offline)
                {
                    statusMsg = Text("当前离线，设备上线后将自动读取版本并检查更新。", "Currently offline. Version and update status will refresh when it comes online.");
                }
                else if (info?.Updating == true)
                {
                    statusMsg = Text("接收端正在安装更新并重载会话…", "Receiver is installing an update and reloading its session…");
                }
                else if (stagedVer is not null)
                {
                    statusMsg = Text(
                        $"已暂存新版 {stagedVer}，下次重启自动升级，也可点击下方立即安装。",
                        $"Version {stagedVer} is staged for next reboot, or install immediately.");
                }
                else if (!isDebian)
                {
                    var platformName = info?.Platform == "windows" ? "Windows" : "Android";
                    statusMsg = newer && targetVer is not null
                        ? Text($"检测到新版 {targetVer}。请在 {platformName} 接收端等待页查看更新提示，或前往 Release 下载新版覆盖安装。",
                               $"New version {targetVer} is available. Update from the {platformName} standby screen or download from GitHub Releases.")
                        : Text($"{platformName} 接收端当前版本 {curVer}" + (_latestRelease is not null ? "（已是最新）。" : "。"),
                               $"{platformName} receiver {curVer}" + (_latestRelease is not null ? " (up to date)." : "."));
                }
                else if (!supported)
                {
                    statusMsg = Text(
                        "当前 Debian 接收端版本尚未启用免 SSH 远程升级，请在该设备执行一次 sudo apt install 升级至新版。",
                        "This Debian receiver does not support remote OTA yet. Install a newer .deb once with sudo apt install on the device.");
                }
                else if (newer && targetVer is not null)
                {
                    statusMsg = Text(
                        $"检测到新版 {targetVer}（优先接收端直连下载，无外网时自动由本机下载并上传）。",
                        $"Update {targetVer} available (direct receiver download, or automatic Windows relay when offline).");
                }
                else
                {
                    var lastNote = info?.LastUpdate is { Status: "failed" } failed
                        ? Text($"（上次升级失败：{TranslateUpdateError(failed.Error ?? "FAILED")}）", $" (Last update failed: {TranslateUpdateError(failed.Error ?? "FAILED")})")
                        : "";
                    statusMsg = Text(
                        $"Debian 接收端 {curVer}" + (_latestRelease is not null ? "，已是最新。支持手动上传已签名 .deb。" : "。支持从 Release 推送或上传本地 .deb。") + lastNote,
                        $"Debian receiver {curVer}" + (_latestRelease is not null ? " (up to date). Local signed .deb upload supported." : ". Supports Release push or signed local .deb upload.") + lastNote);
                }

                var rowStatus = new Label
                {
                    Tag = "ReceiverRowStatus",
                    AutoSize = true,
                    MaximumSize = new Size(statusMaxW, 0),
                    Margin = new Padding(0, 0, 0, 6),
                    Text = statusMsg
                };
                if (!SystemInformation.HighContrast) rowStatus.ForeColor = ScreenBridgeTheme.Muted;
                rowCard.Controls.Add(rowStatus, 0, 1);

                var rowActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = Padding.Empty };
                RoundedButton MakeRowBtn(string text, Func<Task> handler, bool primary = false, bool enabled = true)
                {
                    var btn = new RoundedButton
                    {
                        AutoSize = true,
                        Text = text,
                        Margin = new Padding(0, 0, 6, 4),
                        MinimumSize = new Size(0, 29),
                        Selected = primary,
                        Enabled = enabled && !_updateBusy
                    };
                    ScreenBridgeTheme.Apply(btn, _primaryAction);
                    btn.Click += async (_, _) => await RunUpdateActionAsync(handler);
                    return btn;
                }

                var targetClient = client;
                if (!offline && !needsRepair)
                {
                    if (isDebian && supported)
                    {
                        var canOperate = !_updateBusy && info?.Updating != true;
                        if (stagedVer is not null)
                        {
                            rowActions.Controls.Add(MakeRowBtn(Text($"立即安装 {stagedVer}", $"Install {stagedVer}"), () => ApplyExistingStagedReceiverAsync(targetClient), primary: true, enabled: canOperate));
                            rowActions.Controls.Add(MakeRowBtn(Text("取消暂存", "Cancel staged"), () => CancelStagedReceiverAsync(targetClient), enabled: canOperate));
                        }
                        else if (newer && targetVer is not null)
                        {
                            rowActions.Controls.Add(MakeRowBtn(Text($"立即升级 {targetVer}", $"Upgrade now ({targetVer})"), () => StageReceiverFromReleaseAsync(targetClient, applyNow: true), primary: true, enabled: canOperate));
                            rowActions.Controls.Add(MakeRowBtn(Text("下次重启升级", "Stage for reboot"), () => StageReceiverFromReleaseAsync(targetClient, applyNow: false), enabled: canOperate));
                        }
                        rowActions.Controls.Add(MakeRowBtn(Text("本地 .deb…", "Local .deb…"), () => UploadLocalDebAsync(targetClient), enabled: canOperate));
                    }
                    else if (!isDebian && newer && _latestRelease is { HtmlUrl: { Length: > 0 } })
                    {
                        rowActions.Controls.Add(MakeRowBtn(Text($"打开 {targetVer} 下载页", $"Open {targetVer} release"), () => { OpenLatestReleasePage(); return Task.CompletedTask; }, primary: true));
                    }
                }

                if (rowActions.Controls.Count > 0)
                    rowCard.Controls.Add(rowActions, 0, 2);

                _receiverUpdateRowsPanel.RowStyles.Add(new(SizeType.AutoSize));
                _receiverUpdateRowsPanel.Controls.Add(rowCard, 0, i);
            }
        }
        finally
        {
            _receiverUpdateRowsPanel.ResumeLayout(true);
        }
    }

    async Task DownloadClientUpdateAsync(CancellationToken cancellation = default)
    {
        if (_latestRelease is not { WindowsAsset: { } asset } rel) return;
        var progress = new Progress<int>(p =>
        {
            _clientUpdateProgress = Text($"正在下载并校验 v{rel.CleanVersion}… {p}%", $"Downloading and verifying v{rel.CleanVersion}… {p}%");
            RefreshUpdateUi();
        });
        var downloaded = await _updates.DownloadAndVerifyAssetAsync(rel, asset, _updates.PendingDir, progress, cancellation);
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

    async Task RestartToApplyClientUpdateAsync(bool confirmed = false)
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
        if (!confirmed && MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this, msg, Text("立即重启并更新", "Restart and update"),
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        await SelfUpdateManager.VerifyPendingBeforeLaunchAsync(_settingsFolder, pending);
        if (activeAddress is not null)
        {
            _updates.SaveResumeAfterUpdate(activeAddress);
            await Pause();
        }
        _exitUpdateGate = SelfUpdateManager.LaunchStagedUpdater(pending, relaunch: true);
        if (_desktopSession) return;
        _allowExit = true;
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

    async Task StageReceiverFromReleaseAsync(BoxClient client, bool applyNow, bool confirmed = false, CancellationToken cancellation = default)
    {
        if (_latestRelease is not { ReceiverAsset: { } asset, ReceiverDebVersion: { } debVer } rel) return;
        var versionLabel=UpdateVersion.ReceiverVersionLabel("linux",debVer);
        var address = client.Address.ToString();
        _receiverUpdateTargetAddress = address;
        if (applyNow && !confirmed)
        {
            var confirm = MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
                Text($"将升级接收端 {address} 至 {versionLabel}。\n接收端会话通常需要约 5 秒重新上线，正在投屏的显示器随后会恢复。是否继续？",
                     $"Upgrade receiver {address} to {versionLabel}?\nThe receiver normally takes about 5 seconds to return. Active displays reconnect afterward. Continue?"),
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
            await client.FetchReceiverUpdate(rel.TagName, asset.Name, debVer, cancellation);
            staged = true;
        }
        catch (BoxRequestException error) when (error.Code is "UPDATE_DOWNLOAD_UNAVAILABLE" or "HTTP 503")
        {
            // Expected when the receiver has no Internet / cannot reach GitHub: fall back seamlessly to Windows download + upload.
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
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
            var downloaded = await _updates.DownloadAndVerifyAssetAsync(rel, asset, tempFolder, progress, cancellation);
            try
            {
                _receiverUpdateProgress = Text($"正在上传更新包至接收端 {address}…", $"Uploading update package to {address}…");
                RefreshUpdateUi();
                await client.StageReceiverUpdate(downloaded.FilePath, downloaded.AssetName, debVer, downloaded.SumsBytes, downloaded.SigBytes, cancellation);
            }
            finally
            {
                try { if (File.Exists(downloaded.FilePath)) File.Delete(downloaded.FilePath); } catch { }
            }
        }

        _receiverInfo[address] = await client.Info(cancellation);
        if (!applyNow)
        {
            if (!IsDisposed)
            {
                _settingsStatus.Text = Text(
                    $"已将 {versionLabel} 暂存到接收端，将在下次重启时自动升级。",
                    $"Staged {versionLabel} on the receiver. It will install automatically on next reboot.");
                RefreshUpdateUi();
            }
            return;
        }

        await ApplyReceiverUpdateAndRestoreAsync(client, cancellation);
    }

    async Task UploadLocalDebAsync(BoxClient client, string? selectedPath = null, CancellationToken cancellation = default)
    {
        var address = client.Address.ToString();
        _receiverUpdateTargetAddress = address;
        if (selectedPath is null)
        {
            using var open = new OpenFileDialog
            {
                Title = Text("选择已签名的接收端 .deb 安装包", "Select a signed receiver .deb package"),
                Filter = "Debian package (screenbridge-receiver_*_amd64.deb;wyse-3040-receiver_*_amd64.deb)|screenbridge-receiver_*_amd64.deb;wyse-3040-receiver_*_amd64.deb|Debian package (*.deb)|*.deb"
            };
            if (open.ShowDialog(_settingsWindow.Visible ? _settingsWindow : this) != DialogResult.OK) return;
            selectedPath = open.FileName;
        }
        var debPath = selectedPath;
        var dir = Path.GetDirectoryName(debPath) ?? ".";
        var sumsPath = Path.Combine(dir, "SHA256SUMS.txt");
        var sigPath = Path.Combine(dir, "SHA256SUMS.txt.sig");
        if (!File.Exists(sumsPath) || !File.Exists(sigPath))
        {
            throw new InvalidOperationException(Text(
                "所选 .deb 同目录缺少 SHA256SUMS.txt 或 Ed25519 签名文件 SHA256SUMS.txt.sig，无法通过接收端安全校验。",
                "SHA256SUMS.txt or SHA256SUMS.txt.sig is missing alongside the selected .deb file."));
        }
        var sumsBytes = await File.ReadAllBytesAsync(sumsPath, cancellation);
        var sigBytes = await File.ReadAllBytesAsync(sigPath, cancellation);
        var assetName = Path.GetFileName(debPath);
        var debVer = UpdateVersion.ExtractDebVersion(assetName);
        var versionLabel=UpdateVersion.ReceiverVersionLabel("linux",debVer);

        _receiverUpdateProgress = Text($"正在校验并上传 {versionLabel}…", $"Verifying and uploading {versionLabel}…");
        RefreshUpdateUi();
        await client.StageReceiverUpdate(debPath, assetName, debVer, sumsBytes, sigBytes, cancellation);
        _receiverInfo[address] = await client.Info(cancellation);
        RefreshUpdateUi();

        if (_desktopSession)
        {
            _settingsStatus.Text = Text($"已暂存 {versionLabel}，接收端下次重启将自动升级。", $"Staged {versionLabel} for next reboot.");
            return;
        }

        var choice = MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
            Text($"已上传并校验 {versionLabel}。\n点击「是」立即升级并重启接收端会话，或点击「否」在下次重启时自动升级。",
                 $"Uploaded and verified {versionLabel}.\nClick Yes to install and reload the receiver now, or No to install automatically on next reboot."),
            Text("选择升级时机", "Choose upgrade timing"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (choice == DialogResult.Yes)
            await ApplyReceiverUpdateAndRestoreAsync(client, cancellation);
        else if (!IsDisposed)
            _settingsStatus.Text = Text($"已暂存 {versionLabel}，接收端下次重启将自动升级。", $"Staged {versionLabel} for next reboot.");
    }

    async Task ApplyExistingStagedReceiverAsync(BoxClient client, bool confirmed = false, CancellationToken cancellation = default)
    {
        _receiverUpdateTargetAddress = client.Address.ToString();
        var confirm = confirmed ? DialogResult.OK : MessageBox.Show(_settingsWindow.Visible ? _settingsWindow : this,
            Text($"立即安装已暂存的接收端（{client.Address}）更新包？接收端会话将短暂重启约 5 秒；当前投屏将在升级后自动恢复。",
                 $"Install the staged update on {client.Address} now? The receiver session will reload (~5s); active displays will reconnect automatically."),
            Text("立即安装接收端更新", "Install staged receiver update"),
            MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (confirm != DialogResult.OK) return;
        await ApplyReceiverUpdateAndRestoreAsync(client, cancellation);
    }

    async Task CancelStagedReceiverAsync(BoxClient client, CancellationToken cancellation = default)
    {
        _receiverUpdateTargetAddress = client.Address.ToString();
        await client.CancelStagedReceiverUpdate(cancellation);
        _receiverInfo[client.Address.ToString()] = await client.Info(cancellation);
        if (!IsDisposed)
        {
            _settingsStatus.Text = Text($"已取消 {client.Address} 的待重启更新。", $"Canceled the staged update on {client.Address}.");
            RefreshUpdateUi();
        }
    }

    async Task ApplyReceiverUpdateAndRestoreAsync(BoxClient client, CancellationToken cancellation = default)
    {
        var address = client.Address.ToString();
        _receiverUpdateTargetAddress = address;
        var previousLive = _outputControllers.TryGetValue(address, out var ctrl) && ctrl.Requested ? ctrl.LivePreferences : null;
        var wasLegacy = _client == client && _desiredConnection && previousLive is null;
        var wasExtending = previousLive is not null || wasLegacy;

        _receiverUpdateProgress = Text("正在触发接收端升级…", "Triggering receiver upgrade…");
        RefreshUpdateUi();
        var apply = await client.ApplyReceiverUpdate(cancellation);

        // Pause local Windows virtual displays cleanly without wiping the saved display selection.
        if (wasExtending)
        {
            await PauseLocalCaptureWithoutClearingSelectionAsync(address, client);
        }
        else
        {
            client.ClearLocalLease();
        }

        var installingLabel = UpdateVersion.ReceiverVersionLabel("linux",apply.Version);
        _receiverUpdateProgress = Text($"正在安装 {installingLabel} 并等待接收端重载上线…", $"Installing {installingLabel} and waiting for receiver to come back…");
        RefreshUpdateUi();

        BoxInfo? latestInfo = null;
        var deadline = Stopwatch.StartNew();
        // Give systemd + dpkg a brief head start before polling.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        while (deadline.Elapsed < TimeSpan.FromSeconds(50))
        {
            cancellation.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            try
            {
                var probed = await client.Info(cancellation);
                var jobMatched = !string.IsNullOrEmpty(apply.JobId)
                    ? string.Equals(probed.LastUpdate?.JobId, apply.JobId, StringComparison.Ordinal)
                    : string.Equals(probed.Version, apply.Version, StringComparison.Ordinal);
                if (!probed.Updating && jobMatched)
                {
                    latestInfo = probed;
                    break;
                }
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                // Expected during the 1–3s session reload window.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellation);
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

        await RefreshSingleReceiverAsync(address, cancellation);
        var finalVer = UpdateVersion.ReceiverVersionLabel("linux",latestInfo.Version ?? apply.Version);
        var restored = false;
        if (wasExtending && _pairedReceivers.ContainsKey(address))
        {
            _receiverUpdateProgress = Text($"接收端已升级至 {finalVer}，正在按原配置恢复投屏…",
                $"Receiver upgraded to {finalVer}. Restoring previous display streams…");
            RefreshUpdateUi();
            restored = await RestoreReceiverAfterUpdateAsync(client, latestInfo, previousLive, wasLegacy, cancellation);
        }

        _settingsStatus.Text = restored
            ? Text($"接收端 {address} 已升级至 {finalVer} 并恢复原投屏连接。", $"Receiver {address} upgraded to {finalVer} and restored displays.")
            : Text($"接收端 {address} 已成功升级至 {finalVer}。", $"Receiver {address} upgraded to {finalVer}.");
        SetStatus(() => _settingsStatus.Text);
        RefreshUpdateUi();
    }

    async Task<bool> RestoreReceiverAfterUpdateAsync(BoxClient client, BoxInfo info, ReceiverPreferences? previousLive, bool wasLegacy, CancellationToken cancellation)
    {
        var address = client.Address.ToString();
        if (previousLive is not null && info.OutputStreaming && _inventories.TryGetValue(address, out var latest) && latest.PlaybackSupported != false)
        {
            var effective = previousLive with { Selected = SessionSelection(address, previousLive.Selected ?? []) };
            if (effective.Eligible(latest).Length > 0)
            {
                await WithReceiverLease(client, info, cancellation, async () =>
                {
                    await ConnectOutputs(client, latest, effective, info.ExactOutputModes, cancellation);
                    await ReadInventory(client, cancellation);
                }, shared: UseSharedLease(info, latest));
                UpdateOutputList();
                return _outputControllers.TryGetValue(address, out var postCtrl) && postCtrl.Requested;
            }
            return false;
        }
        if (wasLegacy && _inventories.TryGetValue(address, out var legacyStatus))
        {
            var previousClient = _client;
            if (_client != client) SelectReceiver(address);
            try
            {
                await WithReceiverLease(client, info, cancellation, async () =>
                {
                    await ConnectPrepared(client, legacyStatus, info, cancellation, useDraft: false);
                }, shared: false);
                return (_outputControllers.TryGetValue(address, out var postCtrl) && postCtrl.Requested) ||
                    (_client == client && _desiredConnection);
            }
            finally
            {
                if (previousClient is not null && previousClient != client && _pairedReceivers.ContainsKey(previousClient.Address.ToString()))
                    SelectReceiver(previousClient.Address.ToString());
            }
        }
        return false;
    }

    async Task PauseLocalCaptureWithoutClearingSelectionAsync(string address, BoxClient client)
    {
        if (_client == client) ClearLegacyConnection();
        if (_outputControllers.TryGetValue(address, out var controller) && controller.Requested)
        {
            await controller.StopAsync();
        }
        client.ClearLocalLease();
        if (_client == client)
        {
            await _capture.StopAsync();
            ReleaseLegacyDisplay();
        }
    }
}
