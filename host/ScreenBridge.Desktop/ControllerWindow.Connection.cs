using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly TextBox pairingCode = new() { MaxLength = 6 };
    readonly Button pairButton = new(), refreshButton = new(), connectButton = new(), disconnectButton = new(), startHost = new();
    readonly ComboBox displayChoice = new() { HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = false };
    readonly TextBlock connectionStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = MutedBrush };
    readonly Dictionary<string, DesktopReceiver> inventory = new(StringComparer.Ordinal);
    readonly Dictionary<(string Receiver, string Port, string? Edid), DisplaySplitPlan> activeDrafts = [];
    readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    WindowsSession? windowsSession;
    DisplayInfo? activeDisplay;
    Task? operation;
    bool closing, readyToClose, hostInitialized;
    bool elevationOffered, elevationCancelled;

    void ConfigureOperations()
    {
        pairButton.Content = T("配对", "Pair");
        refreshButton.Content = T("刷新", "Refresh");
        connectButton.Content = T("扩展", "Extend");
        disconnectButton.Content = T("断开", "Disconnect");
        startHost.Content = T("加载已配对接收端", "Load paired receivers");
        AutomationProperties.SetName(pairingCode, T("六位配对码", "Six-digit pairing code"));
        AutomationProperties.SetName(displayChoice, T("接收端物理显示器", "Receiver display"));
        pairButton.Click += async (_, _) => await RunOperation(PairAsync);
        refreshButton.Click += async (_, _) => await RunOperation(() => RefreshAsync(true));
        connectButton.Click += async (_, _) => await RunOperation(ConnectAsync);
        disconnectButton.Click += async (_, _) => await RunOperation(DisconnectAsync);
        startHost.Click += async (_, _) => await RunOperation(StartConnectionHostAsync);
        displayChoice.SelectionChanged += (_, _) => { if (!updating) SelectPhysicalDisplay(); };
        statusTimer.Tick += async (_, _) =>
        {
            if (windowsSession is not null && operation is null && !closing)
                await PollDesktopAsync();
        };
        if (OperatingSystem.IsWindows() && !DashboardLab && !LayoutLab &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "WindowsHost", "ScreenBridge.exe")))
            Opened += async (_, _) => await RunOperation(StartConnectionHostAsync);
        Closing += async (_, e) =>
        {
            if (readyToClose) return;
            if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
                exitRequested = true;
            if (desktopTray is not null && !exitRequested)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            if (windowsSession is null && operation is null && pendingDrafts.Count == 0 && trialDecision is null) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            statusTimer.Stop();
            scanCancellation?.Cancel();
            if (trialDecision is { } activeTrial)
            {
                activeTrial.TrySetResult(false);
                if (operation is { } trialOp)
                {
                    try { await trialOp.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException) { }
                }
            }
            await FlushPendingDraftsAsync();
            if (windowsSession is { } session)
            {
                try { await session.DisposeAsync(); }
                catch (Exception error) when (error is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
            }
            if (operation is { } pending) await pending;
            if (windowsSession is { } pendingSession)
            {
                try { await pendingSession.DisposeAsync(); }
                catch (Exception error) when (error is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
            }
            readyToClose = true;
            Close();
        };
    }

    Control OperationsPanel()
    {
        var buttons = new WrapPanel { Children = { refreshButton, connectButton, disconnectButton } };
        var pairing = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        Place(pairing, pairingCode, 0, 0);
        Place(pairing, pairButton, 1, 0);
        return new StackPanel { Spacing = 6, Children = { startHost, pairing, buttons, connectionStatus } };
    }

    static bool SameScreen(DisplayInfo a,DisplayInfo b)=>a.Connector==b.Connector &&
        StringComparer.OrdinalIgnoreCase.Equals(a.EdidSha256??"",b.EdidSha256??"");

    void ShowReceiverOperations(ReceiverEntry entry, bool remember = true, DisplayInfo? target=null)
    {
        var previous = target ?? (remember ? activeDisplay : null);
        if (remember) RememberPhysicalPlan();
        activeDisplay = null;
        var receiver = inventory.GetValueOrDefault(entry.Id);
        var displays = receiver?.Displays ?? [];
        var connector = previous?.Connector ?? receiver?.SavedConnector;
        var edid = previous is null ? receiver?.SavedEdid : previous.EdidSha256;
        updating = true;
        displayChoice.ItemsSource = displays.Select(item => $"{item.Connector} · {item.Current.Width} × {item.Current.Height} · {item.Current.Rate:0.##} Hz").ToArray();
        displayChoice.SelectedIndex = displays.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(displays,
            item => item.Connector == connector && StringComparer.OrdinalIgnoreCase.Equals(item.EdidSha256, edid)));
        displayChoice.IsVisible = displays.Length > 0;
        width.IsEnabled = height.IsEnabled = displays.Length == 0;
        updating = false;
        pairingCode.Text = "";
        SetOperationsEnabled();
        if (displays.Length > 0) SelectPhysicalDisplay(remember: false);
        RenderConnectionStatus(receiver);
    }

    void SetOperationsEnabled()
    {
        var supported = OperatingSystem.IsWindows();
        startHost.IsVisible = supported && windowsSession is null && (hostInitialized || DashboardLab || LayoutLab);
        var real = selected is { Example: false };
        var paired = selected is { Paired: true };
        var ready = supported && operation is null && scanCancellation is null && !closing;
        var connectedHost = ready && windowsSession is not null;
        changeBar.IsEnabled=operation is null&&!closing;
        pairingCode.IsVisible = pairButton.IsVisible = supported && real && !paired;
        pairingCode.IsEnabled = pairButton.IsEnabled = ready && selected is { CanPair: true };
        refreshButton.IsVisible = connectButton.IsVisible = disconnectButton.IsVisible = paired;
        refreshButton.IsEnabled = connectedHost;
        connectButton.IsEnabled = connectedHost && activeDisplay is not null && columnsValid && rowsValid;
        disconnectButton.IsEnabled = connectedHost && selected is not null && inventory.GetValueOrDefault(selected.Id)?.Requested == true;
        receivers.IsEnabled = operation is null;
        scan.IsEnabled = operation is null;
        lookup.IsEnabled = operation is null && scanCancellation is null;
        SetDashboardActions();
        UpdateTopologyActions();
    }

    void RememberPhysicalPlan()
    {
        if(editingReceiver){CacheEditor();return;}
        if (selected is not null && activeDisplay is { } previous && plan is not null && plan.Matches(previous) && LayoutLab)
            activeDrafts[(selected.Id, previous.Connector, previous.EdidSha256)] = plan;
    }

    void SelectPhysicalDisplay(bool remember = true)
    {
        if (selected is not { } entry || !inventory.TryGetValue(entry.Id, out var receiver) ||
            displayChoice.SelectedIndex < 0 || displayChoice.SelectedIndex >= receiver.Displays.Length) return;
        if (remember) RememberPhysicalPlan();
        var target = receiver.Displays[displayChoice.SelectedIndex];
        activeDisplay = target;
        mode = target.Current;
        var stored = activeDrafts.GetValueOrDefault((entry.Id, target.Connector, target.EdidSha256));
        var draft = ReadDraft(entry.Id)?.Plan;
        var saved = receiver.SavedPlans?.FirstOrDefault(item => item.Matches(target)) ?? receiver.SavedSplit;
        var published=receiver.Config?.Layouts?.FirstOrDefault(layout=>layout.Plan.Matches(target))?.Plan;
        plan = published ?? stored ?? (draft?.Matches(target) == true ? draft : saved?.Matches(target) == true ? saved : DisplaySplitPlan.Create(target, 1, 1));
        try { plan.Calculate(mode); }
        catch (ArgumentException) { plan = DisplaySplitPlan.Create(target, 1, 1); }
        columnsValid = rowsValid = true;
        UpdatingPhysicalSize();
        highlighted.Clear();
        RefreshLayout(writeInputs: true);
        SetOperationsEnabled();
    }

    DisplaySplitPlan? SavedEditorDraft() => editingReceiver && fileDraft!=null ? fileDraft.Plan : selected is {} entry && activeDisplay is {} display
        ? inventory.GetValueOrDefault(entry.Id)?.SavedPlans?.FirstOrDefault(item=>item.Matches(display)) : null;

    void LoadLocalSplitDraft()
    {
        if(operation is not null || SavedEditorDraft() is not {} draft)return;
        if(editingReceiver && fileDraft?.Rotation is {} angle && angle!=activeDisplay?.Rotation)
        {SetEditorResult(T("草稿方向不同，请先核对显示方向。","Check orientation before loading this draft."),true);return;}
        try { draft.Calculate(mode); }
        catch(ArgumentException){Message(T("该草稿不适用于当前分辨率。","Draft does not fit the current resolution."),true);return;}
        if(editingReceiver){undoPlan=plan;sharedLayout=CanShare && (fileDraft?.Shared??sharedLayout);}
        plan=draft;
        columnsValid=rowsValid=true;
        highlighted.Clear();
        RefreshLayout(writeInputs:true);
    }

    void UpdatingPhysicalSize()
    {
        updating = true;
        width.Value = mode.Width;
        height.Value = mode.Height;
        width.IsEnabled = height.IsEnabled = false;
        updating = false;
    }

    async Task RunOperation(Func<Task> action)
    {
        if (operation is not null || closing) return;
        var priorFocus = connectingPlan ? null : FocusManager?.GetFocusedElement();
        var priorStatus = connectionStatus.Text;
        elevationOffered = elevationCancelled = false;
        desktopOperationVersion++;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operation = completion.Task;
        SetOperationsEnabled();
        try { await action(); }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            statusTimer.Stop();
            if (windowsSession is { } session)
            {
                windowsSession = null;
                try { await session.DisposeAsync(); }
                catch (Exception cleanup) when (cleanup is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
            }
            connectionStatus.Text = T("Windows 连接模块已退出。可重新加载接收端。", "The Windows connection module closed. Reload paired receivers to try again.");
            ShowOperationMessage(connectionStatus.Text);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            connectionStatus.Text = error.Message;
            ShowOperationMessage(error.Message);
        }
        finally
        {
            operation = null;
            completion.SetResult();
            SetOperationsEnabled();
            RenderLayoutChanges();
            if (elevationCancelled && !closing)
            {
                connectionStatus.Text = priorStatus;
                priorFocus?.Focus();
            }
        }
    }

    // The dialog and the one permitted retry stay inside the original RunOperation.
    async Task<DesktopReply?> SendConnectAsync(DesktopCommand command, Func<DesktopCommand, Task<DesktopReply>> send)
    {
        if (!command.IsInteractiveConnect || command.ConfirmElevation || operation == null)
            throw new InvalidOperationException(T("连接指令无效。", "Invalid connection request."));
        var reply = await send(command);
        if (reply.ElevationPrompt is not { } prompt) return reply;
        if (closing || cancelRequested) return null;
        if (elevationOffered) throw new InvalidOperationException(T("其他输出需要单独授权，请重新点击连接。",
            "Another output requires separate authorization. Select Connect again."));
        elevationOffered = true;
        if (!await ConfirmElevationAsync(prompt) || closing || cancelRequested)
        {
            elevationCancelled = true;
            return null;
        }
        var progress = T("正在等待 Windows 授权并准备虚拟屏…", "Waiting for Windows approval and preparing virtual displays…");
        var status = connectingPlan ? dashboardStatus : connectionStatus;
        var previous = status.Text;
        status.Text = progress;
        try
        {
            reply = await send(command with { ConfirmElevation = true });
            return reply.ElevationPrompt == null ? reply : throw PreparationChanged();
        }
        finally { if (status.Text == progress) status.Text = previous; }

        InvalidOperationException PreparationChanged() => new(T("虚拟屏配置已变化，请重新点击连接。",
            "Virtual display requirements changed. Select Connect again."));
    }

    async Task<bool> ConfirmElevationAsync(DesktopElevationPrompt prompt)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) ShowDesktopWindow();
        var dialog = Dialog(prompt.Title, narrow ? 416 : 510,
            headerTitle: T("屏桥 · 权限确认", "ScreenBridge · Authorization"), cancelResult: false);
        var cancel = Action(T("取消", "Cancel"), () => Close(false));
        var confirm = Action(prompt.ConfirmText, () => Close(true));
        Primary(confirm);
        var title = Label(19, TextBrush, true);
        title.Text = prompt.Title;
        title.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        title.TextTrimming = Avalonia.Media.TextTrimming.None;
        var body = Hint(prompt.Message);
        body.FontSize = 14;
        var actions = Buttons(cancel, confirm);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        dialog.SetBody(new StackPanel { Margin = new Thickness(20), Spacing = 16, Children =
        {
            title,
            new ScrollViewer { MaxHeight = Math.Clamp(ClientSize.Height - 246, 160, 350), Content = body,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
            actions
        } });
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(false); }
        };
        return await dialog.ShowDialog<bool>(this);

        Task Close(bool value) { dialog.Close(value); return Task.CompletedTask; }
    }

    void ShowOperationMessage(string? message)
    {
        dashboardStatus.Text = message;
        if (managingReceiver) toolsMessage.Text = message;
        if (editingReceiver && message is not null) SetEditorResult(message,true);
        if (workspace.Content == topologyPage) topologyStatus.Text = message;
        if (settingsDialog is not null) settingsStatus.Text = message;
    }

    async Task StartConnectionHostAsync()
    {
        if (windowsSession is not null) { hostInitialized = true; return; }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { windowsSession = await WindowsSession.OpenAsync(chinese, arguments.Contains("--test-profile"), arguments.Contains("--sign-in"), deadline.Token); }
        catch (FileNotFoundException)
        {
            hostInitialized = true;
            RenderDashboard();
            throw new InvalidOperationException(T("请使用包含 WindowsHost 的控制端构建。", "Use the controller build that includes WindowsHost."));
        }
        catch
        {
            hostInitialized = true;
            RenderDashboard();
            throw;
        }
        hostInitialized = true;
        if (closing) return;
        StartDashboardUpdates(windowsSession.InitialReply);
    }

    void StartDashboardUpdates(DesktopReply initialReply)
    {
        statusTimer.Start();
        ApplyDashboardReply(initialReply);
    }

    bool pollingDesktop;
    int desktopOperationVersion;

    async Task PollDesktopAsync()
    {
        if (pollingDesktop || operation is not null || closing || windowsSession is not { } session) return;
        var version = desktopOperationVersion;
        pollingDesktop = true;
        try
        {
            var reply = await session.TryReadSnapshotAsync();
            if (reply is not null && version == desktopOperationVersion && operation is null && !closing && windowsSession == session)
                ApplyDashboardReply(reply);
            else if(reply is not null)session.ForgetPoll();
        }
        catch (DesktopCommandException error)
        {
            if (!closing && operation is null)
                ShowOperationMessage(error.Message);
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            if (!closing && operation is null)
                await RunOperation(() => Task.FromException(new IOException("Windows connection module stopped.", error)));
        }
        finally { pollingDesktop = false; }
    }

    async Task PairAsync()
    {
        if (selected is not { Example: false, CanPair: true, Fingerprint: not null, DeviceId: not null } entry) return;
        var code = pairingCode.Text;
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit))
            throw new InvalidOperationException(T("请输入接收端显示的六位配对码。", "Enter the six-digit code shown on the receiver."));
        pairingCode.Text = "";
        await StartConnectionHostAsync();
        connectionStatus.Text = T("正在配对…", "Pairing…");
        var response = await windowsSession!.SendAsync(new DesktopCommand("pair", entry.Address, entry.Fingerprint, entry.DeviceId, Code: code));
        if (response.Receiver is not { } receiver) throw new IOException("Pairing did not return a receiver.");
        StoreReceiver(receiver);
        UpdateReceiverList(entry.Id);
        if (selected is { } current) ShowReceiverOperations(current);
    }

    async Task RefreshAsync(bool explicitRefresh)
    {
        if (selected is not { Paired: true } entry || windowsSession is not { } session) return;
        var response = await session.SendAsync(new DesktopCommand("refresh", entry.Address, entry.Fingerprint));
        if (response.Receiver is { } receiver) UpdateInventory(entry, receiver, explicitRefresh);
    }

    async Task ReadCachedStatusAsync()
    {
        if (selected is not { Paired: true } entry || windowsSession is not { } session) return;
        var response = await session.SendAsync(new DesktopCommand("list"));
        if (response.Receivers?.FirstOrDefault(item => item.Address == entry.Address && item.Fingerprint == entry.Fingerprint) is { } receiver)
            UpdateInventory(entry, receiver);
    }

    async Task ConnectAsync()
    {
        if (selected is not { Paired: true } entry || windowsSession is not { } session || activeDisplay is not { } display ||
            plan is null || !columnsValid || !rowsValid) return;
        var split = plan.ColumnWeights.Length > 1 || plan.RowWeights.Length > 1;
        if (split && inventory.GetValueOrDefault(entry.Id)?.SplitPlayback != true)
            throw new InvalidOperationException(T("此接收端仅支持整屏扩展。", "This receiver supports full-display extension."));
        if (split && (plan.Calculate(mode).Count(region => region.Selected) is < 1 or > 2))
            throw new InvalidOperationException(T("请选择一到两个分区。", "Select one or two regions."));
        connectionStatus.Text = T("正在启动 Windows 扩展屏…", "Starting Windows extended displays…");
        var response = await SendConnectAsync(new DesktopCommand("connect", entry.Address, entry.Fingerprint,
            Connector: display.Connector, Edid: display.EdidSha256, Plan: split ? plan : null), request => session.SendAsync(request));
        if (response?.Receiver is { } receiver) UpdateInventory(entry, receiver);
    }

    async Task DisconnectAsync()
    {
        if (selected is not { Paired: true } entry || windowsSession is not { } session) return;
        var response = await session.SendAsync(new DesktopCommand("disconnect", entry.Address, entry.Fingerprint));
        if (response.Receiver is { } receiver) UpdateInventory(entry, receiver);
    }

    void StoreReceiver(DesktopReceiver receiver)
    {
        var id = $"{receiver.DeviceId}-{receiver.Fingerprint}";
        inventory[id] = receiver;
        var entry = new ReceiverEntry(id, receiver.Address, receiver.Platform ?? "", false, 1920, 1080,
            receiver.Fingerprint, receiver.DeviceId, Paired: true);
        var index = devices.FindIndex(d => d.Id == id || d.Fingerprint == receiver.Fingerprint || d.Paired && d.Address == receiver.Address);
        if (index >= 0) devices[index] = entry;
        else devices.Insert(0, entry);
    }

    void UpdateInventory(ReceiverEntry entry, DesktopReceiver receiver, bool explicitRefresh = false)
    {
        var previous = inventory.GetValueOrDefault(entry.Id);
        StoreReceiver(receiver);
        if (selected?.Id != entry.Id) return;
        var current = devices.First(item => item.Address == receiver.Address && item.Paired);
        if (current.Id != entry.Id || current.Platform != entry.Platform || previous is null ||
            !previous.Displays.Select(item => (item.Connector, item.EdidSha256, item.Current)).SequenceEqual(receiver.Displays.Select(item => (item.Connector, item.EdidSha256, item.Current))))
        {
            UpdateReceiverList(current.Id);
            if (current.Id == entry.Id) ShowReceiverOperations(current);
        }
        else RenderConnectionStatus(receiver, explicitRefresh);
    }

    void RenderConnectionStatus(DesktopReceiver? receiver, bool explicitRefresh = false)
    {
        if (receiver is null)
        {
            connectionStatus.Text = selected is { Example: false } && !OperatingSystem.IsWindows()
                ? T("可预览并保存布局。实际扩展目前由 Windows 端提供。", "Layout previews and drafts are available. Windows provides display extension.") : "";
            return;
        }
        var live = receiver.Outputs.Count(output => output.State == "streaming" && !output.Occupied);
        var unverified = receiver.Outputs.Any(output => output.State == "rendering_unverified" && !output.Occupied);
        connectionStatus.Text = receiver.Issue ?? receiver.Outputs.FirstOrDefault(output => output.Error is not null && !output.Occupied)?.Error ??
            (live > 0 ? T($"已连接 {live} 路", $"{live} outputs connected") : unverified ? T("已解码，待确认画面", "Decoding; picture unverified") :
                receiver.Requested ? T("等待接收端画面…", "Waiting for the receiver picture…") :
                explicitRefresh ? T("显示器状态已刷新", "Displays refreshed") : T("已配对", "Paired"));
    }
}
