using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    enum DisplayFilter { All, Connected, Available, Attention }

    readonly ContentControl workspace = new();
    readonly StackPanel receiverRows = new() { Spacing = 4 };
    readonly StackPanel displayRows = new() { Spacing = 3 };
    readonly Dictionary<string, DisplayRowView> displayedRows = new(StringComparer.Ordinal);
    readonly Dictionary<string, ReceiverNavView> receiverNavigation = new(StringComparer.Ordinal);
    readonly TextBlock dashboardTitle = new() { FontSize = 25, FontWeight = FontWeight.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis };
    readonly TextBlock dashboardSummary = new() { Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock planSummary = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBlock planHint = new() { Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock planState = new() { Foreground = MutedBrush };
    readonly TextBlock planChanges=new(){Foreground=WarningBrush,TextWrapping=TextWrapping.Wrap};
    readonly TextBlock compactSummary=new(){TextWrapping=TextWrapping.Wrap};
    readonly Button compactAction=new();
    readonly TextBlock dashboardStatus = new() { Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
    readonly CheckBox resumeAtSignIn = new();
    readonly CheckBox followPower = new();
    readonly Button connectPlan = new(), savePlan = new(), disconnectPlan = new();
    readonly Button showAll = new(), refreshAll = new();
    readonly Button receiverOptions=new(), disconnectReceiver=new(), undoSelection=new();
    readonly TextBlock scopeHeading=Section("");
    readonly TextBlock sharedNotice=new(){Foreground=WarningBrush,TextWrapping=TextWrapping.Wrap};
    bool validForPlayback;
    readonly Button selectAvailable = new(), clearSelection = new(), openLayout = new(), openSettings = new();
    readonly Button[] filterButtons = [new(), new(), new(), new()];
    readonly ComboBox streamProfiles = new();
    readonly Button applySplitPlan = new();
    DesktopDashboard? dashboard;
    Control? dashboardPage;
    Control displayPage=null!, settingsWorkspace=null!;
    DisplayFilter displayFilter;
    string? receiverFilter, detailKey;
    string[] receiverNavigationKeys = [];
    bool renderingDashboard, editingReceiver, connectingPlan, cancelRequested;

    void AddReceiverNavigation(ReceiverEntry entry)
    {
        var button = Nav(Action("", () => NavigateAsync(entry)));
        MenuItem? disconnect = null, settings = null;
        if (entry.Paired)
        {
            var menu = new ContextMenu();
            void AddItem(string label, Func<Task> action) => menu.Items.Add(Item(label, action));
            static MenuItem Item(string label, Func<Task> action)
            {
                var item = new MenuItem { Header = label };
                item.Click += async (_, _) => await action();
                return item;
            }
            AddItem(T("查看显示器", "View displays"), () => RunOperation(() => FocusReceiverAsync(entry)));
            AddItem(T("查看全部", "Show all"), () => RunOperation(ShowAllDisplaysAsync));
            disconnect = Item(T("断开此接收端", "Disconnect this receiver"), async () =>
            {
                if(operation!=null)return;
                await RunOperation(()=>FocusReceiverAsync(entry));
                if(selected?.Id==entry.Id)await DisconnectCurrentAsync();
            });
            settings = Item(T("接收端设置", "Receiver settings"), () => OpenReceiverSettingsAsync(entry));
            menu.Items.Add(disconnect);
            menu.Items.Add(settings);
            AddItem(T("连接与维护", "Connection tools"), () => OpenReceiverToolsAsync(entry));
            AddItem(T("重新配对", "Re-pair"), () => OpenReceiverToolsAsync(entry, "pair"));
            AddItem(T("移除接收端", "Remove receiver"), () => OpenReceiverToolsAsync(entry, "remove"));
            button.ContextMenu = menu;
        }
        var name=Label(14,TextBrush,true);var status=Small("");
        var label=new Grid{ColumnDefinitions=new ColumnDefinitions("23,*"),ColumnSpacing=7};
        Place(label,Symbol(entry.Platform,20),0,0);
        Place(label,new StackPanel{Spacing=2,Children={name,Small(entry.Address),status}},1,0);
        button.Content=label;button.Padding=new Thickness(7,8);
        SizeReceiverButton(button);
        receiverNavigation.Add(entry.Id, new ReceiverNavView(button, disconnect, settings,name,status));
        receiverRows.Children.Add(button);
    }

    void SetDashboardActions()
    {
        if (LayoutLab) return;
        var enabled = operation is null && !closing && (windowsSession is not null || DashboardLab);
        if(DashboardLab)startHost.IsVisible=false;
        var rows = dashboard?.Rows ?? [];
        foreach (var view in displayedRows.Values)
        {
            var row=view.Model;
            view.Box.IsEnabled=enabled && row.Checkable && (row.Checked || row.Available);
            ToolTip.SetTip(view.Box,!row.Available&&!row.Checked?row.Status:null);
        }
        foreach(var group in groupsShown.Values)
        {
            group.Box.IsEnabled=enabled&&group.Model.Rows.Any(row=>row.Checkable&&(row.Checked||row.Available));
            foreach(var child in group.Children)child.Action.IsEnabled=enabled;
            group.Remedy.IsEnabled=enabled;
        }
        foreach(var nav in receiverNavigation.Values)nav.Button.IsEnabled=operation==null || connectingPlan;
        allDisplays.IsEnabled=showAll.IsEnabled=operation==null || connectingPlan;
        addDevice.IsEnabled=operation==null;
        selectAvailable.IsEnabled = enabled && displayedRows.Values.Any(view=>view.Model is {Available:true,Checkable:true,Checked:false});
        clearSelection.IsEnabled = enabled && displayedRows.Values.Any(view=>view.Model is {Checkable:true,Checked:true});
        savePlan.IsVisible=undoSelection.IsVisible=dashboard?.Dirty==true;
        savePlan.IsEnabled=undoSelection.IsEnabled=enabled && dashboard?.Dirty == true;
        connectPlan.IsEnabled = connectingPlan ? !cancelRequested : enabled && (mainAction!=PrimaryAction.Apply||dashboard?.MainActionEnabled==true);
        connectPlan.IsVisible=!narrow && devices.Any(item=>item.Paired);
        compactAction.IsVisible=devices.Any(item=>item.Paired);
        if (connectingPlan) connectPlan.Content = cancelRequested?T("正在取消…","Cancelling…"):T("取消连接", "Cancel connection");
        compactAction.Content=connectPlan.Content;compactAction.IsEnabled=connectPlan.IsEnabled;
        disconnectPlan.IsVisible=dashboard?.Active==true;
        disconnectPlan.IsEnabled = enabled && dashboard?.Active == true;
        if (trayDisconnectAll is not null) trayDisconnectAll.IsEnabled = dashboard?.Active == true;
        retryOnly.IsEnabled=enabled;
        refreshAll.IsEnabled = receiverOptions.IsEnabled = disconnectReceiver.IsEnabled = enabled;
        connectReceiver.IsEnabled=enabled && dashboard?.Dirty!=true;
        ToolTip.SetTip(connectReceiver, dashboard?.Dirty == true
            ? T("仅连接此设备的已保存方案。请先保存或撤销勾选更改。", "Use this device’s saved plan. Save or discard pending edits first.")
            : T("仅连接此设备的已保存方案。", "Connect this device’s saved plan."));
        resumeAtSignIn.IsEnabled=followPower.IsEnabled=enabled&&rows.Any(row=>row.Checked);
        openLayout.IsEnabled = openSettings.IsEnabled = enabled;
        if(!OperatingSystem.IsWindows())receiverOptions.IsEnabled=operation is null && selected is not null;
        if(editingReceiver)UpdateEditorActions();
        displayTabs.IsEnabled=enabled || !OperatingSystem.IsWindows() && operation==null;
        toolsWorkspace.IsEnabled=enabled;
        refreshDevice.IsEnabled=wakeShortcut.IsEnabled=touchShortcut.IsEnabled=enabled;
        streamProfiles.IsEnabled = enabled && dashboard?.Active != true;
    }

    async Task SendDashboardAsync(string action, string? address = null, string? fingerprint = null, string? rowKey = null, bool? value = null)
    {
        if (windowsSession is not { } session) return;
        await SendDashboardCommandAsync(session, new DesktopCommand(action, address, fingerprint, RowKey: rowKey, Value: value));
    }

    async Task SendDashboardCommandAsync(WindowsSession session, DesktopCommand command)
    {
        var reply = command.IsInteractiveConnect ? await SendConnectAsync(command, request => session.SendAsync(request))
            : await session.SendAsync(command);
        if (reply != null) ApplyDashboardReply(reply);
    }

    async Task ConnectDashboardAsync()
    {
        if (windowsSession is not { } session) return;
        if (connectingPlan)
        {
            cancelRequested=true;SetDashboardActions();
            try { await session.CancelPendingAsync(); }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { dashboardStatus.Text = error.Message; }
            return;
        }
        if(mainAction==PrimaryAction.Arrange){await RunOperation(OpenDisplayLayoutAsync);return;}
        if(mainAction==PrimaryAction.Retry){await RetryAsync(retries);return;}
        if(mainAction==PrimaryAction.Repair){await ShowAddReceiverAsync(receiverFilter);return;}
        if(mainAction==PrimaryAction.Choose)
        {
            await RunOperation(ShowAllDisplaysAsync);
            planExpanded=false;UpdateCompactPanel();listScroll.Offset=default;
            displayedRows.Values.FirstOrDefault(view=>view.Model.Checkable)?.Box.Focus();
            return;
        }
        if(dashboard is {Legacy:false,RemovedOutputs:{Length:>0} affected} && !await ConfirmAsync(T("确认本机连接变化","Confirm local changes"),
            T("以下画面将断开，未列出的画面继续使用。","These streams will disconnect. Other displays stay connected.")+"\n"+string.Join("\n",affected)))return;
        await RunConnectionAsync(()=>SendDashboardAsync("connect-plan"));
    }

    async Task RunConnectionAsync(Func<Task> action)
    {
        if(operation!=null || connectingPlan)return;
        var previousStatus = dashboardStatus.Text;
        var previousFocus = FocusManager?.GetFocusedElement();
        connectingPlan=true;cancelRequested=false;
        var initialStatus=T("正在连接，等待接收端确认画面…","Connecting, waiting for playback confirmation…");
        dashboardStatus.Text=initialStatus;
        try { await RunOperation(action); }
        finally
        {
            connectingPlan = cancelRequested = false;
            var cancelled = elevationCancelled;
            var status = dashboardStatus.Text == initialStatus ? (cancelled ? previousStatus : null) : dashboardStatus.Text;
            var focusFailed = false;
            if(focusAfterConnection && !closing)
            {
                focusAfterConnection=false;
                var entry=devices.FirstOrDefault(item=>item.Address==receiverFilter && item.Paired);
                dashboardStatus.Text=null;
                await RunOperation(()=>SendDashboardAsync("focus",entry?.Address,entry?.Fingerprint));
                if (!string.IsNullOrEmpty(dashboardStatus.Text)) focusFailed = true;
            }
            var postFocusStatus = focusFailed ? dashboardStatus.Text : status;
            RenderDashboard();
            if (cancelled || !string.IsNullOrEmpty(postFocusStatus)) dashboardStatus.Text = postFocusStatus;
            if (cancelled && !closing) previousFocus?.Focus();
        }
    }

    void ApplyDashboardReply(DesktopReply reply)
    {
        if (reply.Dashboard is { } snapshot) dashboard = snapshot;
        if (settingsPage != null && desktopSettings is { } settings && reply.Dashboard?.CanChangeGpu is bool idle && idle != settings.CanChangeGpu)
        {
            desktopSettings = settings with { CanChangeGpu = idle };
            if (settingsTab == 1) RenderSettings();
        }
        if (reply.Receivers is { } records)
        {
            var valid = records.Select(item => item.Fingerprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
            devices.RemoveAll(item => item.Paired && !valid.Contains(item.Fingerprint!));
            foreach (var record in records) StoreReceiver(record);
            foreach(var id in inventory.Keys.Where(id=>devices.All(device=>device.Id!=id)).ToArray())inventory.Remove(id);
            devices.Sort((first,second)=>string.CompareOrdinal(first.Address,second.Address));
            if (managingReceiver && !devices.Any(d => d.Id == toolsDevice && d.Address == receiverFilter))
            {
                LeaveReceiverTools();
                receiverFilter=null;selected=null;resizeReceiverNavigation?.Invoke();
            }
            var focus = receiverFilter is null ? null : devices.FirstOrDefault(item => item.Address == receiverFilter);
            if (focus is not null && !editingReceiver)
            {
                selected = focus;
                var current = inventory.GetValueOrDefault(focus.Id);
                activeDisplay = current?.Displays.FirstOrDefault();
            }
            else if(receiverFilter!=null&&!editingReceiver){receiverFilter=null;selected=null;}
        }
        RenderLayoutChanges();
        RefreshOpenConfiguration();
        RenderDashboard();
    }

    bool focusAfterConnection;
    Task NavigateAsync(ReceiverEntry? entry)
    {
        if(editingReceiver && entry?.Id==selected?.Id && entry!=null)return ReturnFromSettingsAsync();
        if(!connectingPlan)return RunOperation(()=>entry is null?ShowAllDisplaysAsync():FocusReceiverAsync(entry));
        // Allow reading cached screens during a connection. Only change host focus after the operation returns.
        focusAfterConnection=true;
        ShowLocalScope(entry);
        return Task.CompletedTask;
    }

    void ShowLocalScope(ReceiverEntry? entry)
    {
        LeaveReceiverTools();
        LeaveReceiverEditor();
        if(entry!=null && receiverFilter==null)allListState=CaptureListState();
        receiverFilter = entry?.Address;
        resizeReceiverNavigation?.Invoke();
        displayFilter = DisplayFilter.All;
        detailKey = null;
        if(entry!=null){selected=entry;activeDisplay=inventory.GetValueOrDefault(entry.Id)?.Displays.FirstOrDefault();}
        ShowDashboardPage();
        if(entry==null && allListState is {} last){allListState=null;RestoreListState(last);}
    }

    async Task FocusReceiverAsync(ReceiverEntry entry)
    {
        ShowLocalScope(entry);
        if (entry.Paired) await SendDashboardAsync("focus", entry.Address, entry.Fingerprint);
    }

    async Task ShowAllDisplaysAsync()
    {
        ShowLocalScope(null);
        await SendDashboardAsync("focus");
    }

    void ShowDashboardPage()
    {
        LeaveReceiverTools();
        LeaveReceiverEditor();
        if(narrow){planExpanded=false;UpdateCompactPanel();}
        listScroll.Offset=default;
        workspace.Content = dashboardPage;
        RenderDashboard();
    }

    Task RefreshDashboardAsync() => selected is { Paired: true } entry && entry.Address == receiverFilter
        ? SendDashboardAsync("refresh", entry.Address, entry.Fingerprint) : SendDashboardAsync("refresh-all");
}
