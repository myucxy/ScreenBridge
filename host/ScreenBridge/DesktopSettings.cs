using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    async Task<DesktopReply> ExecuteDesktopSettingsCommand(DesktopCommand command, CancellationToken cancellation)
    {
        _settingsStatus.Text = "";
        var address = command.Address;
        var preferences = _updates.ReadPreferences();
        BoxClient Receiver() => RequireDesktopReceiver(command);
        switch (command.Action)
        {
            case "settings-read":
                UpdateHostStatus();
                HydrateCachedRelease();
                if(address!=null)return ReadDesktopDashboard() with {Settings=ReadDesktopSettings(Receiver())};
                break;
            case "settings-language" when command.Name is "zh-CN" or "en":
                ChangeLanguage(command.Name);
                break;
            case "settings-startup":
                _startupAlwaysSwitch.Checked = command.Value == true;
                break;
            case "settings-desktop-shortcut":
                ToggleDesktopShortcut();
                break;
            case "settings-start-menu-shortcut":
                ToggleStartMenuShortcut();
                break;
            case "settings-mirror":
                _layoutMode.SelectedIndex = command.Value == true ? 1 : 0;
                break;
            case "settings-performance-overlay" when command.Value is bool enabled:
                StreamingPerformanceStore.SaveOverlay(_settingsFolder, enabled);
                _settingsStatus.Text = Text("性能叠加设置已保存，下次连接或重连时生效。", "Overlay preference saved. Applies on the next connection or reconnect.");
                break;
            case "settings-privacy-screen-cover" when command.Value is bool enabled:
                StreamingPerformanceStore.SavePrivacyScreenCover(_settingsFolder, enabled);
                if (RefreshPrivacyCoverState(applyImmediately: false))
                    await ApplyWindowsPower();
                SyncPrivacyMonitorTimer();
                _settingsStatus.Text = Text("远控隐私屏联动设置已保存并立即生效。", "Remote privacy screen cover preference saved and applied.");
                break;
            case "settings-performance" when command.Name is "balanced" or "low_latency" or "sharp_text":
                StreamingPerformanceStore.Save(_settingsFolder, StreamingPerformanceStore.Parse(command.Name));
                _settingsStatus.Text = Text("性能与画质档位已保存，将在下次连接时生效。", "Performance mode saved. Applies on the next connection.");
                break;
            case "settings-experimental":
                var experimentalTarget=Receiver();
                _preferences.Save(experimentalTarget,_preferences.Read(experimentalTarget) with {Experimental=command.Value==true});
                if(_client==experimentalTarget)UpdateProfiles();
                break;
            case "settings-idle" when command.Number is { } seconds && IdleOptions.Contains(seconds):
                await Receiver().SetIdleTimeout(seconds, cancellation);
                await RefreshSingleReceiverAsync(address!, cancellation);
                break;
            case "settings-wake":
                await Receiver().WakeDisplay(cancellation);
                await RefreshSingleReceiverAsync(address!, cancellation);
                break;
            case "settings-display":
                await OpenPage("ms-settings:display");
                break;
            case "settings-recall":
                var recalled = WindowsDisplay.FindVirtualDisplays().Sum(WindowsDisplay.Recall);
                _settingsStatus.Text = Text($"已召回 {recalled} 个窗口。", $"Windows brought back: {recalled}.");
                break;
            case "settings-prepare":
                await PrepareWindows(SelectedLayout, installDriver: true, cancellation);
                break;
            case "settings-apply-gpu" when address == null && command.Fingerprint == null && command.Value == true &&
                command.Name is "auto" or "integrated" or "discrete" or "default":
                RequireDisplayIdle();
                _gpuSummary = null;
                var targetGpu = ResolveConfirmedGpu(command.Name, command.ExpectedGpu, HostGpuPolicy.Read());
                await DriverSetup.RequestVirtualDisplayGpuPreference(targetGpu, cancellation);
                _settingsStatus.Text = Text("已应用虚拟屏渲染显卡设置。", "Virtual display GPU preference applied.");
                break;
            case "settings-pair-video":
                var video = Receiver();
                var videoInfo = await video.Info(cancellation);
                if (videoInfo.OutputStreaming || videoInfo.Updating || ReceiverSessionActive(video) || video.HasLease ||
                    (await video.Status(cancellation)).Usage is "busy" or "shared" or "owned")
                    throw new InvalidOperationException(Text("请在没有画面使用时修复视频配对。逐屏连接请重试失败的画面。", "Repair video pairing when idle. For independent streams, retry the failed display."));
                SelectReceiver(video.Address.ToString());
                await PairVideo(cancellation);
                break;
            case "settings-log":
                var log = _multi.LatestLogPath() ?? (File.Exists(_capture.LogPath) ? _capture.LogPath : null);
                await OpenPage(log ?? throw new InvalidOperationException(Text("尚无串流日志。", "No streaming log exists yet.")));
                break;
            case "settings-network":
                await _setup.AllowNetwork(_multi.CapturePaths(), cancellation);
                _settingsStatus.Text = Text("已允许专用局域网串流。", "Streaming is allowed on private local networks.");
                break;
            case "settings-touch" when command.Value is bool enable:
                var receiver = Receiver();
                if (!enable)
                {
                    if (_touchOwner == receiver) StopDesktopTouch();
                }
                else await StartDesktopTouchAsync(receiver, command.RowKeys ?? [], command.Generation, cancellation);
                break;
            case "settings-auto-update":
                _updates.SavePreferences(preferences with { AutoCheckUpdates = command.Value == true });
                break;
            case "settings-prerelease":
                _updates.SavePreferences(preferences with { IncludePrereleases = command.Value == true });
                _updateCheckGeneration++;
                _latestRelease = _updates.ReadCachedLatestRelease(command.Value == true);
                await RunUpdateActionAsync(() => CheckForUpdatesAsync(forceNetwork: false, silent: true, cancellation));
                break;
            case "settings-update-check":
                await RunUpdateActionAsync(() => CheckForUpdatesAsync(forceNetwork: true, silent: false, cancellation));
                break;
            case "settings-update-download":
                await RunUpdateActionAsync(() => DownloadClientUpdateAsync(cancellation));
                break;
            case "settings-update-on-exit":
                await RunUpdateActionAsync(ToggleApplyClientUpdateOnExitAsync);
                break;
            case "settings-update-restart":
                await RunUpdateActionAsync(() => RestartToApplyClientUpdateAsync(confirmed: true));
                return new DesktopReply(Settings: ReadDesktopSettings(), Restarting: _exitUpdateGate is not null);
            case "settings-receiver-stage":
            case "settings-receiver-install":
            case "settings-receiver-apply":
            case "settings-receiver-cancel":
            case "settings-receiver-upload":
                await UpdateDesktopReceiverAsync(Receiver(), command, cancellation);
                break;
            case "settings-release-page":
                OpenLatestReleasePage();
                break;
            default:
                return new DesktopReply(Error: Text("无法识别设置操作。", "Unknown settings operation."));
        }
        var settingsTarget = address != null && _pairedReceivers.TryGetValue(address, out var target) &&
            StringComparer.OrdinalIgnoreCase.Equals(command.Fingerprint, target.Fingerprint) ? target : null;
        return ReadDesktopDashboard() with { Settings = ReadDesktopSettings(settingsTarget) };
    }

    async Task UpdateDesktopReceiverAsync(BoxClient client, DesktopCommand command, CancellationToken cancellation)
    {
        var info = _receiverInfo.GetValueOrDefault(client.Address.ToString());
        if (info?.UpdateSupported != true || info.Platform is "windows" or "android" || _offlineReceivers.Contains(client.Address.ToString()))
            throw new InvalidOperationException(Text("当前接收端不支持远程更新。", "Remote updates are unavailable for this receiver."));
        await RunUpdateActionAsync(command.Action switch
        {
            "settings-receiver-stage" => () => StageReceiverFromReleaseAsync(client, applyNow: false, cancellation: cancellation),
            "settings-receiver-install" => () => StageReceiverFromReleaseAsync(client, applyNow: true, confirmed: true, cancellation: cancellation),
            "settings-receiver-apply" => () => ApplyExistingStagedReceiverAsync(client, confirmed: true, cancellation: cancellation),
            "settings-receiver-cancel" => () => CancelStagedReceiverAsync(client, cancellation),
            "settings-receiver-upload" when command.Name is { } path && Path.IsPathFullyQualified(path) &&
                !path.StartsWith(@"\\", StringComparison.Ordinal) && Path.GetExtension(path).Equals(".deb", StringComparison.OrdinalIgnoreCase)
                => () => UploadLocalDebAsync(client, path, cancellation),
            _ => throw new ArgumentException(Text("请选择本机已签名的 .deb 安装包。", "Select a local signed .deb installer."))
        });
    }

    // Settings only. A regular dashboard poll never opens the XML or enumerates adapters.
    internal static string? ResolveConfirmedGpu(string mode, string? expected, IReadOnlyList<HostGpuAdapter> adapters)
    {
        var name = HostGpuPolicy.Resolve(mode, adapters);
        if (name != expected || name == null && mode is "integrated" or "discrete")
            throw new InvalidOperationException(Text("显卡列表已更改，请重新确认。", "The GPU list changed. Review the selection again."));
        return name;
    }

    (long Epoch, long Tick, string Language, WindowsDisplay.GpuDiagnostics Summary)? _gpuSummary;
    WindowsDisplay.GpuDiagnostics ReadGpuSummary()
    {
        var epoch = MultiDisplay.TopologyEpoch;
        var now = Environment.TickCount64;
        if (_gpuSummary is { } cached && cached.Epoch == epoch && cached.Language == Current && now - cached.Tick < 5000)
            return cached.Summary;
        var summary = WindowsDisplay.ReadGpuDiagnostics();
        _gpuSummary = (epoch, now, Current, summary);
        return summary;
    }

    DesktopSettings ReadDesktopSettings(BoxClient? target=null)
    {
        RefreshUpdateUi(reloadPending: true);
        var updates = _updates.ReadPreferences();
        target??=_client;
        var address = target?.Address.ToString();
        var box = address is null ? null : _inventories.GetValueOrDefault(address);
        var info = address is null ? null : _receiverInfo.GetValueOrDefault(address);
        var preferences = target is null ? new ReceiverPreferences() : SafeReadPreferences(target);
        var receivers = _pairedReceivers.Values.Select(client =>
        {
            var endpoint = client.Address.ToString();
            var device = _receiverInfo.GetValueOrDefault(endpoint);
            var online = device is not null && !_offlineReceivers.Contains(endpoint) && !_repairReasons.ContainsKey(endpoint);
            var version = device?.Version is { Length: > 0 } ver ? UpdateVersion.ReceiverVersionLabel(device.Platform, ver) : Text("未知版本", "Unknown version");
            return new DesktopDeviceUpdate(endpoint, client.Fingerprint, PlatformTagFor(endpoint), version,
                online && HasNewerReceiverRelease(device) ? TargetReleaseVersionForReceiver(device) : null,
                device?.StagedUpdate is { } staged ? UpdateVersion.ReceiverVersionLabel("linux", staged.Version) : null,
                online, device?.UpdateSupported == true && device.Platform is not ("windows" or "android"), device?.Updating == true);
        }).OrderBy(receiver => receiver.Address, StringComparer.Ordinal).ToArray();
        var wakeSupported = info?.DisplayWake ?? (info?.Platform == "linux" && info?.HostDisplayPower == true);
        var message = !string.IsNullOrEmpty(_settingsStatus.Text) ? _settingsStatus.Text : target == _touchErrorOwner ? _touchError ?? "" : "";
        var gpu = ReadGpuSummary();
        return new DesktopSettings(Current, DesktopIntegration.ReadStartupAlways(_settingsFolder), DesktopIntegration.HasDesktopShortcut(),
            DesktopIntegration.HasStartMenuShortcut(), DesktopFrontendPath ?? AppContext.BaseDirectory, address, target?.Fingerprint, SelectedLayout == "mirror",
            StreamingPerformanceStore.ToWireValue(StreamingPerformanceStore.Read(_settingsFolder)), preferences.Experimental, box?.IdleSeconds,
            info?.HostDisplayPower == true, target != null && target == _touchOwner && _touchRun is { IsCancellationRequested: false }, info?.TouchReturn == true,
            _hostStatus.Text, target==_client?_dpi.Text:"", updates.AutoCheckUpdates, updates.IncludePrereleases, _clientVersionBadge.Text, _clientUpdateStatus.Text,
            HasNewerClientRelease(), _pendingClientUpdate?.Version, _pendingClientUpdate?.ApplyOnExit == true, _latestRelease?.Body, receivers, message, wakeSupported, _latestRelease is not null,
            StreamingPerformanceStore.ReadOverlay(_settingsFolder), gpu.Summary, gpu.Options, gpu.Preference, gpu.Recommended, CanMaintainDisplays,
            StreamingPerformanceStore.ReadPrivacyScreenCover(_settingsFolder));
    }
}
