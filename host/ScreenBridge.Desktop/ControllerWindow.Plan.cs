using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly TextBlock liveNumber=Label(32,AccentBrush,true),liveLabel=Label(13),hiddenCount=Small("");
    readonly StackPanel planItems=new(){Spacing=8};
    readonly Grid meter=new(){ColumnSpacing=4,Height=5};
    readonly Button expandPlan=new();
    readonly Button retryOnly=new();
    readonly TextBlock planScope=Small("");
    DesktopCommand? pendingRetry;
    bool Retrying(DisplayRoute route)=>pendingRetry is {} retry && retry.Fingerprint==route.Row.Fingerprint && retry.Address==route.Row.Address &&
        retry.Connector==route.Display?.Connector && retry.RowKey==route.Display?.RegionId;
    readonly TextBlock changeHint=new(){TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=MutedBrush};
    readonly Dictionary<string,(TextBlock Name,TextBlock State)> planLines=[];
    readonly StackPanel displayPanel=new(){Spacing=9};
    readonly Grid pageBody=new(){ColumnDefinitions=new ColumnDefinitions("*,278"),ColumnSpacing=15};
    readonly ScrollViewer planScroll=new(),listScroll=new();
    readonly Border footerBar=new(),selectionNote=new();
    readonly StackPanel planPanel=new(){Spacing=10};
    readonly Border planDivider=Divider();
    readonly StackPanel powerOptions=new();
    Grid planTotals=null!;
    StackPanel headerStats=null!;
    readonly Button showHidden=new();
    bool narrow,planExpanded;
    enum PrimaryAction { Apply, Arrange, Choose, Retry, Repair }
    PrimaryAction mainAction;
    DesktopCommand[] retries=[];
    static Border Divider()=>new(){Height=1,Background=OutlineBrush};

    Control BuildDashboardPage()
    {
        var page=new Grid{Margin=new Thickness(20,12,20,14),RowDefinitions=new RowDefinitions("Auto,*,Auto,Auto,Auto"),RowSpacing=5};
        var header=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),RowDefinitions=new RowDefinitions("Auto,Auto"),ColumnSpacing=8,RowSpacing=6,Margin=new Thickness(0,0,0,6)};
        var heading=new StackPanel{Spacing=4,Children={dashboardTitle,dashboardSummary}};
        dashboardSummary.FontSize=13;
        Open(showAll,T("查看全部","All displays"),()=>NavigateAsync(null));Quiet(showAll);
        Open(refreshAll,T("刷新","Refresh"),()=>RunOperation(RefreshDashboardAsync));Quiet(refreshAll);
        Open(receiverOptions,T("接收端设置","Receiver settings"),()=>selected is {} entry?OpenReceiverSettingsAsync(entry,null,receiverOptions):Task.CompletedTask);
        Open(disconnectReceiver,T("断开此设备","Disconnect device"),DisconnectCurrentAsync);
        Open(connectReceiver,T("连接此设备","Connect device"),ConnectDeviceAsync);
        Open(addDevice,T("＋ 添加接收端","＋ Add receiver"),()=>ShowAddReceiverAsync());
        displayTabs=ReceiverTabs(false);
        var actions=Buttons(showAll,refreshAll,disconnectReceiver,connectReceiver,addDevice,displayTabs);
        actions.VerticalAlignment=VerticalAlignment.Center;
        Place(header,heading,0,0);Place(header,actions,1,0);
        void HeaderLayout()
        {
            var w=header.Bounds.Width;
            var stacked=w<(receiverFilter!=null?(chinese?810:965):650);
            actions.MaxWidth=stacked?Math.Max(260,w):chinese?530:670;
            Grid.SetColumn(actions,stacked?0:1);Grid.SetRow(actions,stacked?1:0);Grid.SetColumnSpan(actions,stacked?2:1);
            Grid.SetColumnSpan(heading,stacked?2:1);
        }
        header.SizeChanged+=(_,_)=>HeaderLayout();showAll.PropertyChanged+=(_,e)=>{if(e.Property==IsVisibleProperty)HeaderLayout();};
        Place(page,header,0,0);
        Open(selectAvailable,T("全选本页","Select visible"),()=>ChangeVisibleAsync(true));Quiet(selectAvailable);
        Open(clearSelection,T("取消本页勾选","Clear visible"),()=>ChangeVisibleAsync(false));Quiet(clearSelection);
        displayPanel.Children.Add(Pair(scopeHeading,Line(selectAvailable,clearSelection)));
        var filters=Buttons(filterButtons);
        for(var i=0;i<filterButtons.Length;i++)
        {
            var filter=(DisplayFilter)i;var button=filterButtons[i];button.FontSize=13;button.Padding=new Thickness(9,4);button.MinHeight=28;
            button.Click+=(_,_)=>{displayFilter=filter;RenderDashboard();listScroll.Offset=default;};
        }
        displayPanel.Children.Add(filters);displayRows.Spacing=9;
        changeHint.FontSize=12;
        changeHint.Text=T("勾选只修改本机方案。分区的连接和释放立即生效。","Selections edit this PC’s plan. Connect and Release act immediately.");
        displayPanel.Children.Add(changeHint);
        emptyTitle.TextWrapping=TextWrapping.Wrap;emptyAction.HorizontalAlignment=HorizontalAlignment.Center;
        Open(emptyAction,"",()=>{
            if (!devices.Any(entry => entry.Paired)) return ShowAddReceiverAsync();
            if (displayFilter != DisplayFilter.All) { displayFilter = DisplayFilter.All; RenderDashboard(); return Task.CompletedTask; }
            if (receiverFilter != null) return RunOperation(RefreshDashboardAsync);
            return RunOperation(ShowAllDisplaysAsync);
        });Primary(emptyAction);
        emptyPanel.Children.Add(emptyTitle);emptyPanel.Children.Add(emptyHint);emptyPanel.Children.Add(emptyAction);
        displayPanel.Children.Add(displayRows);
        Open(showHidden,T("查看全部","Show all"),()=>NavigateAsync(null));Quiet(showHidden);
        hiddenCount.Foreground=WarningBrush;selectionNote.Child=Pair(hiddenCount,showHidden);displayPanel.Children.Add(selectionNote);
        displayPanel.Children.Add(Field(T("串流档位","Streaming profile"),streamProfiles));
        streamProfiles.SelectionChanged+=async (_,_)=>{
            if(!renderingDashboard && streamProfiles.SelectedIndex>=0 && windowsSession is {} session)
            {
                await RunOperation(async()=>ApplyDashboardReply(await session.SendAsync(new DesktopCommand("stream-profile",Number:streamProfiles.SelectedIndex))));
                var errorMessage = dashboardStatus.Text;
                RenderDashboard();
                if (!string.IsNullOrEmpty(errorMessage)) dashboardStatus.Text = errorMessage;
            }
        };
        listScroll.Content=Card(displayPanel);listScroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        Place(pageBody,listScroll,0,0);
        resumeAtSignIn.Content=T("登录 Windows 后自动连接","Connect at sign-in");
        followPower.Content=T("跟随 Windows 熄屏和唤醒","Follow Windows display power");
        resumeAtSignIn.FontSize=followPower.FontSize=13;
        resumeAtSignIn.IsCheckedChanged+=async (_,_)=>{if(!renderingDashboard){await RunOperation(()=>SendDashboardAsync("resume-at-sign-in",value:resumeAtSignIn.IsChecked));var msg=dashboardStatus.Text;RenderDashboard();if(!string.IsNullOrEmpty(msg))dashboardStatus.Text=msg;}};
        followPower.IsCheckedChanged+=async (_,_)=>{if(!renderingDashboard){await RunOperation(()=>SendDashboardAsync("follow-power",value:followPower.IsChecked));var msg=dashboardStatus.Text;RenderDashboard();if(!string.IsNullOrEmpty(msg))dashboardStatus.Text=msg;}};
        Open(connectPlan,"",ConnectDashboardAsync);Primary(connectPlan);
        Open(savePlan,T("仅保存默认方案","Save default only"),()=>RunOperation(()=>SendDashboardAsync("save-plan")));
        Open(disconnectPlan,"",DisconnectAllConfirmedAsync);Quiet(disconnectPlan);
        Open(undoSelection,T("撤销本次勾选","Discard selection edits"),()=>RunOperation(()=>SendDashboardAsync("discard-selection")));Quiet(undoSelection);
        planPanel.Children.Add(Pair(Section(T("本机连接方案","Local plan")),new Border{Child=planScope,CornerRadius=new CornerRadius(6),Padding=new Thickness(7,3),Background=OutlineBrush}));
        headerStats=Line(liveNumber,liveLabel);planPanel.Children.Add(headerStats);planPanel.Children.Add(meter);planPanel.Children.Add(planItems);
        planPanel.Children.Add(planDivider);planSummary.FontWeight=FontWeight.SemiBold;planState.FontSize=12;
        planTotals=Pair(planSummary,planState);planPanel.Children.Add(planTotals);
        planHint.FontSize=planChanges.FontSize=13;
        planPanel.Children.Add(new Border{Background=BackgroundBrush,CornerRadius=new CornerRadius(9),Padding=new Thickness(10),Child=new StackPanel{Spacing=4,Children={planChanges,planHint}}});
        Open(retryOnly,"",()=>RetryAsync(retries));
        planPanel.Children.Add(Stretch(connectPlan));planPanel.Children.Add(Stretch(retryOnly));planPanel.Children.Add(Stretch(savePlan));planPanel.Children.Add(Stretch(undoSelection));
        powerOptions.Children.Add(resumeAtSignIn);powerOptions.Children.Add(followPower);planPanel.Children.Add(powerOptions);
        planPanel.Children.Add(Stretch(disconnectPlan));
        planScroll.Content=Card(planPanel);planScroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        Place(pageBody,planScroll,1,0);Place(page,pageBody,0,1);
        Open(compactAction,"",ConnectDashboardAsync);Primary(compactAction);
        Open(expandPlan,"",()=>{planExpanded=!planExpanded;UpdateCompactPanel();return Task.CompletedTask;});
        var compactButtons=Line(expandPlan,compactAction);compactButtons.HorizontalAlignment=HorizontalAlignment.Right;
        footerBar.Child=Card(new StackPanel{Spacing=5,Children={compactSummary,compactButtons}});footerBar.IsVisible=false;
        Place(page,footerBar,0,2);Place(page,startHost,0,3);Place(page,dashboardStatus,0,4);
        dashboardStatus.FontSize=12;dashboardStatus.MaxLines=2;dashboardStatus.TextTrimming=TextTrimming.CharacterEllipsis;
        pageBody.SizeChanged+=(_,e)=>{
            var compact=e.NewSize.Width<(chinese?814:860);
            if(compact==narrow)return;
            narrow=compact;planExpanded=false;UpdateCompactPanel();
        };
        return page;
    }

    void UpdateCompactPanel()
    {
        var hasPaired = devices.Any(item => item.Paired);
        var showSidePlan = !narrow && hasPaired;
        footerBar.IsVisible = narrow && hasPaired;
        connectPlan.IsVisible = showSidePlan;
        var targetPlanWidth = showSidePlan ? 278.0 : 0.0;
        if (pageBody.ColumnDefinitions.Count >= 2 &&
            (pageBody.ColumnDefinitions[1].Width.GridUnitType != GridUnitType.Pixel || Math.Abs(pageBody.ColumnDefinitions[1].Width.Value - targetPlanWidth) > 0.5))
        {
            pageBody.ColumnDefinitions[1].Width = new GridLength(targetPlanWidth);
        }
        var targetSpacing = showSidePlan ? 15.0 : 0.0;
        if (Math.Abs(pageBody.ColumnSpacing - targetSpacing) > 0.5)
            pageBody.ColumnSpacing = targetSpacing;
        Grid.SetColumn(planScroll, narrow ? 0 : 1);
        listScroll.IsVisible = !narrow || !planExpanded || !hasPaired;
        planScroll.IsVisible = hasPaired && (!narrow || planExpanded);
        expandPlan.Content = planExpanded ? T("返回列表", "Back to list") : T("展开方案", "Plan details");
    }

    void RenderDashboard()
    {
        if(LayoutLab)return;
        var all=dashboard?.Rows??[];
        var entries=devices.Where(entry=>entry.Paired).ToArray();
        var current=devices.FirstOrDefault(entry=>entry.Address==receiverFilter);
        var receivers=entries.Select(entry=>inventory.GetValueOrDefault(entry.Id)).OfType<DesktopReceiver>().ToArray();
        var scoped=receivers.Where(receiver=>receiverFilter is null||receiver.Address==receiverFilter).ToArray();
        var first=entries.Length==0 && current is null;
        var screens=scoped.Where(item=>item.Online).Sum(item=>item.Displays.Length);
        var online=scoped.Count(item=>item.Online);var live=scoped.Sum(ConfirmedCount);
        var occupied=scoped.Where(item=>item.Online).Sum(item=>item.Outputs.Count(output=>output.Occupied));
        var summary=current==null?T($"{online}/{scoped.Length} 台在线",$"{online}/{scoped.Length} online"):$"{PlatformName(current.Platform)} · {current.Address}";
        dashboardTitle.Text=current==null?T("全部显示器","All displays"):DisplayName(current);ToolTip.SetTip(dashboardTitle,dashboardTitle.Text);
        dashboardSummary.Text=first?T("通过局域网连接你的其他屏幕","Connect displays on your network"):summary+
            T($" · {screens} 块实体屏 · 本机已连接 {live} 路",$"  ·  {screens} {(screens==1?"display":"displays")}  ·  {live} local {(live==1?"stream":"streams")}")+
            (occupied>0?T($" · 他机占用 {occupied} 路",$"  ·  {occupied} in use by other PCs"):"");
        scopeHeading.Text=current==null?T("远端显示器","Remote displays"):T("此设备的显示器","Device displays");
        showAll.IsVisible=current!=null;addDevice.IsVisible=current is null&&!first;refreshAll.IsVisible=!first;
        displayTabs.IsVisible=receiverOptions.IsVisible=current?.Paired==true || current!=null&&!OperatingSystem.IsWindows();
        disconnectReceiver.IsVisible=current!=null && scoped.FirstOrDefault()?.Requested==true;
        disconnectReceiver.Content=live>0?T($"断开此设备 · {live} 路",$"Disconnect device ({live})"):T("断开此设备","Disconnect device");
        connectReceiver.IsVisible=current!=null && !disconnectReceiver.IsVisible && dashboard is {Legacy:false,Mirror:false} && scoped.FirstOrDefault() is {Online:true,SavedCount:>0};
        groups=GroupDisplays(all);
        var local=groups.Where(group=>current==null||group.Rows[0].Address==current.Address).ToArray();
        var names=new[]{T("全部","All"),T("已连接","Connected"),T("可用","Available"),T("需处理","Attention")};
        for(var i=0;i<filterButtons.Length;i++)
        {
            var filter=(DisplayFilter)i;var button=filterButtons[i];var active=filter==displayFilter;
            button.Content=$"{names[i]}  {local.Count(group=>group.Matches(filter))}";
            button.Background=active?SelectedBrush:Brushes.Transparent;button.Foreground=active?AccentBrush:MutedBrush;
            button.BorderBrush=active?AccentBrush:OutlineBrush;
        }
        var visible=local.Where(group=>group.Matches(displayFilter)).ToArray();
        RenderGroups(visible);
        foreach(var key in rowControls.Keys.Except(displayedRows.Keys).ToArray())rowControls.Remove(key);
        var hidden=groups.Sum(group=>group.Selected)-visible.Sum(group=>group.Selected);
        selectionNote.IsVisible=hidden>0;hiddenCount.Text=T($"另有 {hidden} 路已选，未在本页显示",$"{hidden} selected streams hidden");
        displayPanel.Children[0].IsVisible=displayPanel.Children[1].IsVisible=changeHint.IsVisible=!first;
        headerStats.IsVisible=meter.IsVisible=planItems.IsVisible=planTotals.IsVisible=powerOptions.IsVisible=planDivider.IsVisible=!first;
        UpdateCompactPanel();
        RenderReceiverNavigation();RenderPlan(entries,receivers);
        settingsLabel.Text=dashboard?.ClientUpdate==true?T("设置 · 有更新","Settings · Update"):dashboard?.ReceiverUpdates>0?T($"设置 · {dashboard.ReceiverUpdates} 台可更新",$"Settings · {dashboard.ReceiverUpdates} updates"):T("设置与偏好","Settings");
        dashboardStatus.Text=pendingRetry is {} retry?T($"正在重试 {retry.Address} 的失败画面…",$"Retrying a failed stream on {retry.Address}…"):dashboard?.Message;
        ToolTip.SetTip(dashboardStatus,dashboardStatus.Text);
        SetDashboardActions();
    }

    void RenderPlan(ReceiverEntry[] entries,DesktopReceiver[] receivers)
    {
        var routes=groups.SelectMany(group=>group.Routes).ToArray();
        retries=groups.Where(group=>group.Receiver is {Online:true}).SelectMany(group=>group.Routes.Where(route=>route.Output?.Retryable==true).Select(route=>RetryCommand(group.Receiver!,route))).ToArray();
        var selectedCount=groups.Sum(group=>group.Selected);var saved=receivers.Sum(receiver=>receiver.SavedCount);
        var active=receivers.Sum(ConfirmedCount);var failed=retries.Length;var dirty=dashboard?.Dirty==true;
        var removed=dashboard?.RemovedOutputs??[];var added=dashboard?.AddCount??0;
        liveNumber.Text=active.ToString();liveNumber.Foreground=failed>0?WarningBrush:AccentBrush;
        liveLabel.Text=T("路已连接","connected")+(failed>0?T($"  ·  {failed} 路需处理",$"  ·  {failed} failed"):"");
        if(meter.Children.Count!=routes.Length)
        {
            meter.Children.Clear();meter.ColumnDefinitions=new ColumnDefinitions();
            for(int i=0;i<routes.Length;i++){meter.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));Place(meter,new Border{CornerRadius=new CornerRadius(3)},i,0);}
        }
        for(int i=0;i<routes.Length;i++)((Border)meter.Children[i]).Background=routes[i].Confirmed?AccentBrush:routes[i].Output?.Retryable==true?WarningBrush:OutlineBrush;
        if(!entries.Select(entry=>entry.Id).SequenceEqual(planLines.Keys))
        {
            planLines.Clear();planItems.Children.Clear();
            foreach(var entry in entries)
            {
                var name=Label(13);var state=Small("");planLines.Add(entry.Id,(name,state));planItems.Children.Add(Pair(name,state));
            }
        }
        foreach(var entry in entries)
        {
            var group=groups.Where(group=>group.Entry?.Id==entry.Id);var count=group.Sum(group=>group.Selected);
            var live=inventory.TryGetValue(entry.Id,out var device)?ConfirmedCount(device):0;
            var line=planLines[entry.Id];line.Name.Text=DisplayName(entry);ToolTip.SetTip(line.Name,$"{line.Name.Text} · {entry.Address}");
            line.State.Text=T($"已选 {count} · 已连 {live}",$"{count} selected · {live} live");line.State.Foreground=device?.Outputs.Any(item=>item.Retryable)==true?WarningBrush:MutedBrush;
        }
        planSummary.Text=T($"已选 {selectedCount} 路",$"{selectedCount} selected");planState.Foreground=dirty?WarningBrush:MutedBrush;
        planState.Text=dirty?T($"未保存 · 默认 {saved} 路",$"Unsaved · {saved} saved"):T($"默认 {saved} 路 · 已保存",$"{saved} saved");
        var changed=removed.Length>0||added>0;
        var single=dashboard?.Legacy==true;
        planScope.Text=single?dashboard?.SingleAddress??T("当前设备","This device"):T("全部设备","All devices");
        planChanges.IsVisible=!single && (dirty||changed);
        planChanges.Text=T($"新增 {added} 路 · 保留 {dashboard?.RetainCount??0} 路 · 断开 {removed.Length} 路",$"Add {added} · Keep {dashboard?.RetainCount??0} · Stop {removed.Length}");
        var pending=routes.Count(route=>route.Row.Checked && !route.Confirmed && route.Output is {Local:true,Occupied:false,State:"starting" or "video_pairing" or "rendering_unverified"});
        var repair=receiverFilter!=null && dashboard?.Rows.Any(row=>row.Address==receiverFilter && row.Action=="repair")==true;
        var temporary=routes.Any(route=>route.Row.SessionOverride=="temporary");
        var released=routes.Any(route=>route.Row.SessionOverride=="released");
        mainAction=single?dashboard?.MainActionDisconnect==true?PrimaryAction.Arrange:PrimaryAction.Apply:
            dirty||changed?PrimaryAction.Apply:repair?PrimaryAction.Repair:failed>0?PrimaryAction.Retry:
            released && active==0 && selectedCount>0?PrimaryAction.Apply:
            temporary||released?active>0?PrimaryAction.Arrange:PrimaryAction.Choose:
            dashboard?.MainActionDisconnect==true && added==0 && removed.Length==0?PrimaryAction.Arrange:
            selectedCount==0 && removed.Length==0 && dashboard?.Legacy!=true?PrimaryAction.Choose:PrimaryAction.Apply;
        retryOnly.IsVisible=failed>0 && mainAction!=PrimaryAction.Retry;
        retryOnly.Content=T($"仅重试失败的 {failed} 路",$"Retry {failed} failed");
        planHint.Text=entries.Length==0?T("添加接收端并勾选屏幕后，可保存为默认方案。","Add a receiver and select displays to save a default plan."):
            single?T($"仅连接 {dashboard?.SingleAddress}。勾选方案用于扩展桌面。",$"Connect only {dashboard?.SingleAddress}. The plan is for extended displays."):
            removed.Length>0?T("将断开\n","Disconnecting\n")+string.Join('\n',removed):
            dirty?T("应用后才会更改当前连接。","Current streams change only when applied."):
            mainAction==PrimaryAction.Retry?T("仅重试失败画面，保留其他连接。","Only failed streams will retry."):
            temporary || released?T("临时连接和已释放分区不改变默认方案。","Temporary connections and releases leave the saved plan unchanged."):
            pending>0?T($"{pending} 路等待接收端确认画面。",$"{pending} awaiting playback confirmation."):
            receivers.Any(receiver=>receiver.Sleeping && receiver.Requested)?T("已跟随 Windows 待机。","In standby with Windows."):
            selectedCount==0?T("先勾选要使用的显示器。","Select displays to connect."):
            active==selectedCount && routes.All(item=>item.Row.Checked==item.Confirmed) && !planChanges.IsVisible?T("当前连接与默认方案一致。","Current streams match the saved plan."):dashboard?.PlanHint;
        planHint.IsVisible=!string.IsNullOrWhiteSpace(planHint.Text);
        compactSummary.Text=planChanges.IsVisible?planChanges.Text:T($"已连接 {active} 路 · 已选 {selectedCount} 路",$"{active} connected · {selectedCount} selected");
        if(failed>0)compactSummary.Text+=T($" · {failed} 路需处理",$" · {failed} failed");
        connectPlan.Content=mainAction switch {
            PrimaryAction.Arrange=>T("排列屏幕","Arrange displays"),PrimaryAction.Choose=>T("选择显示器","Select displays"),
            PrimaryAction.Retry=>T($"仅重试失败的 {failed} 路",$"Retry {failed} failed"),PrimaryAction.Repair=>T("重新配对","Re-pair"),
            _ when dashboard?.Legacy==true=>dashboard.MainAction,_ when dirty=>T("保存并应用更改","Save and apply"),
            _ when dashboard?.Active==true=>T("应用已保存方案","Apply saved plan"),_=>T($"连接 {selectedCount} 路",$"Connect {selectedCount}")};
        disconnectPlan.Content=active>0?T($"断开本机全部 {active} 路",$"Disconnect all ({active})"):T("断开本机全部","Disconnect this PC");
        renderingDashboard=true;
        try
        {
            resumeAtSignIn.IsChecked=dashboard?.MixedResume==true?null:dashboard?.ResumeAtSignIn==true;
            followPower.IsChecked=dashboard?.MixedFollow==true?null:dashboard?.FollowWindows!=false;
            if(streamProfiles.Parent is Control field)field.IsVisible=dashboard?.Legacy==true && dashboard.Profiles.Length>0;
            if(!((streamProfiles.ItemsSource as string[])??[]).SequenceEqual(dashboard?.Profiles??[]))streamProfiles.ItemsSource=dashboard?.Profiles??[];
            streamProfiles.SelectedIndex=dashboard?.SelectedProfile??-1;
        }
        finally{renderingDashboard=false;}
    }

    static DesktopCommand RetryCommand(DesktopReceiver receiver,DisplayRoute route)=>new("retry-output",receiver.Address,receiver.Fingerprint,
        DeviceId:receiver.DeviceId,Connector:route.Display!.Connector,Edid:route.Display.EdidSha256,RowKey:route.Display.RegionId,
        Generation:receiver.Generation,Epoch:receiver.Config?.Epoch);

    DesktopCommand? LatestRetry(DesktopCommand original)=>retries.FirstOrDefault(item=>item with{Generation=original.Generation}==original);
    async Task RetryAsync(DesktopCommand[] targets)
    {
        if(windowsSession is not {} session || operation!=null)return;
        await RunConnectionAsync(async()=>{
            var errors=new List<string>();
            foreach(var original in targets)
            {
                if(cancelRequested)break;
                if(LatestRetry(original) is not {} command)continue;
                pendingRetry=command;RenderDashboard();
                try{ApplyDashboardReply(await session.SendAsync(command));}
                catch(InvalidOperationException error){errors.Add($"{command.Address} · {error.Message}");}
                finally{pendingRetry=null;RenderDashboard();}
            }
            if(errors.Count>0)ShowOperationMessage(string.Join('\n',errors));
        });
    }
    async Task ConnectDeviceAsync()
    {
        if(selected is not {} entry || entry.Address!=receiverFilter || !inventory.TryGetValue(entry.Id,out var receiver) || windowsSession is not {} session)return;
        await RunConnectionAsync(async()=>ApplyDashboardReply(await session.SendAsync(new DesktopCommand("connect-device",receiver.Address,receiver.Fingerprint,Generation:receiver.Generation))));
    }
}
