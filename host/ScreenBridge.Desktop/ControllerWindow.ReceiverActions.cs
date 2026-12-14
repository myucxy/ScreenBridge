using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    enum ChangeKind { Device, Layout, Direction, Reload, ClearStale }
    sealed record Review(ChangeKind Kind,DesktopCommand? Command,int LocalRoutes,bool Occupied,string Routes);
    Review? pendingChange;
    TaskCompletionSource<bool>? trialDecision;
    bool ValidAxes=>columnsValid&&rowsValid;
    bool Whole=>plan?.Slots.Length==1;
    bool DeviceReady=>selected is {Paired:true} && EditorReceiver is {Online:true} device && !staleEditor &&
        MatchesBasis(device) && (windowsSession!=null||DashboardLab) && device.Config?.Rotating==null;
    bool CanShare=>EditorReceiver?.Config?.CanShare==true;
    static bool OnPanel(DesktopOutput output,DisplayInfo screen)=>output.Connector==screen.Connector ||
        output.Connector.StartsWith(screen.Connector+"~",StringComparison.Ordinal);
    static bool InUse(DesktopOutput output)=>output.Occupied || output.State is "streaming" or "starting" or "video_pairing" or "rendering_unverified" or "in_use" or "reserved" ||
        output.Local && output.State is "paused" or "waiting_host";
    DesktopOutput[] ActiveRoutes=>EditorReceiver?.Outputs.Where(InUse).ToArray()??[];
    int LocalRoutes=>activeDisplay is {} d?ActiveRoutes.Count(o=>OnPanel(o,d)&&!o.Occupied):0;
    bool Occupied=>activeDisplay is {} d && ActiveRoutes.Any(o=>OnPanel(o,d) && (o.Occupied||o.State=="in_use"));
    string LayoutRouteKey=>activeDisplay is {} screen?string.Join('|',ActiveRoutes.Where(o=>OnPanel(o,screen)).Select(o=>o.Connector+":"+o.Occupied).Order()):"";
    bool ChangeRequested=>EditorReceiver?.Config?.Changes?.Any(c=>c.Connector==activeDisplay?.Connector&&c.State=="pending")==true;
    bool NeedApproval=>Occupied||LocalRoutes>0;
    bool DirectionBlocked=>Occupied || EditorReceiver?.Sleeping==true || (LocalRoutes>0 && ActiveRoutes.Any(o=>!o.Occupied && !OnPanel(o,activeDisplay!)));
    bool HasStaleLayout=>activeDisplay is {} screen && EditorReceiver is {} dev &&
        dev.Config?.Layouts?.Any(l=>l.Plan.Connector==screen.Connector &&
            (!l.Plan.Matches(screen) || !(dev.Published??[]).Any(p=>p.Parent==screen.Connector)))==true;
    bool CanSubmit(ChangeKind kind)
    {
        if(kind==ChangeKind.Reload)return EditorReceiver!=null;
        if(!DeviceReady || EditorReceiver is not {} device)return false;
        if(kind==ChangeKind.Device)return (device.Config!=null || device.Tools?.LegacyPower==true) && DeviceDirty && (device.IdleSeconds==null || standby.SelectedIndex>=0);
        if(kind==ChangeKind.ClearStale)return HasStaleLayout && activeDisplay is {Active:true,LinkBad:false} && !device.Sleeping && !NeedApproval;
        if(activeDisplay is not {Active:true,LinkBad:false} || plan==null || !ValidAxes || device.Sleeping)return false;
        if(kind==ChangeKind.Direction)return device.Config?.CanRotate==true && TurnPending && !DirectionBlocked;
        return ScreenDirty && !TurnPending && validForPlayback && (Whole||device.SplitPlayback) && !ChangeRequested &&
            (!NeedApproval || device.Config?.LayoutApproval==true && (!Occupied||Whole||sharedLayout));
    }

    void UpdateEditorActions()
    {
        if(!editingReceiver || loadingEditor || selected is not {} entry)return;
        var device=EditorReceiver;
        bool idle=operation==null && !closing && trialDecision==null,hasScreen=activeDisplay!=null && plan!=null;
        deviceTitle.Text=DisplayName(entry);ToolTip.SetTip(deviceTitle,deviceTitle.Text);
        var count=device?.Displays.Length??0;
        deviceMeta.Text=$"{PlatformName(entry.Platform)} · {entry.Address} · "+T($"{count} 块实体屏",$"{count} {(count==1?"display":"displays")}");
        deviceOnline.Text=device?.Online==true?T("在线","Online"):T("离线预览","Offline preview");
        deviceOnline.Foreground=device?.Online==true?AccentBrush:WarningBrush;
        editorHeader.IsEnabled=idle && pendingChange==null;baseFields.IsEnabled=idle;splitFields.IsEnabled=idle;portRow.IsEnabled=idle;
        editorControls.IsEnabled=idle;editorConflict.IsEnabled=idle;
        saveDevice.IsEnabled=idle && CanSubmit(ChangeKind.Device);
        SelectedButton(saveDevice, saveDevice.IsEnabled);
        var stale=staleEditor||MissingScreen;
        var hasStaleLayout=!stale && HasStaleLayout;
        sharedNotice.Text=stale?(MissingScreen?T("原屏已拔出或更换。草稿保留在原接口。","Display removed or replaced. Draft kept for the original screen."):
            T("接收端已更新。请核对最新设置后再提交。","Receiver changed. Review the latest settings before applying.")):
            hasStaleLayout?T("此接口保留了另一块旧显示器的分区布局，可点击清除以整理记录。","This port has a stale split layout from a different display. You can clear it."):"";
        editorConflict.IsVisible=sharedNotice.IsVisible=stale||hasStaleLayout;
        clearStaleLayout.IsVisible=hasStaleLayout;
        clearStaleLayout.IsEnabled=idle && CanSubmit(ChangeKind.ClearStale);
        rebaseConfig.IsVisible=reloadConfig.IsVisible=stale;
        rebaseConfig.IsEnabled=device!=null && !MissingScreen && (activeDisplay==null || device.Displays.Any(d=>SameScreen(d,activeDisplay) && d.Current==activeDisplay.Current && d.Rotation==activeDisplay.Rotation));
        reloadConfig.IsEnabled=device!=null;
        RenderPorts(device);
        splitFields.IsVisible=editorControls.IsVisible=hasScreen;
        layoutBar.IsVisible=hasScreen && pendingChange?.Kind!=ChangeKind.Layout;
        noScreen.IsVisible=!hasScreen;noScreen.Text=count>1?T("请选择要设置的物理显示器。","Choose a physical display to edit."):T("暂未检测到屏幕。接入后会自动刷新。","Waiting for the receiver to detect a display.");
        if(!OperatingSystem.IsWindows())manualSize.IsVisible=!entry.Paired;
        orientation.IsEnabled=idle && device?.Config?.CanRotate==true && hasScreen && ValidAxes && !MissingScreen;
        tryDirection.IsVisible=TurnPending && device?.Config?.CanRotate==true && trialDecision==null;
        tryDirection.IsEnabled=idle && CanSubmit(ChangeKind.Direction);
        tryDirection.Content=LocalRoutes>0?T("暂停并试转","Pause and try"):T("试用 15 秒","Try for 15s");
        rotationHint.Text=!hasScreen?"":device?.Config?.CanRotate!=true?T("该接收端不支持远程旋转。","Remote rotation is unavailable."):
            !TurnPending || trialDecision!=null?"":DirectionBlocked?T("此屏被占用或无法单独暂停，仅可预览。","In use or unable to pause independently. Preview only."):
            T("先试用并保留方向，再应用分屏。未确认会自动恢复。","Try and keep the orientation before applying regions. Unconfirmed changes revert.");
        rotationHint.IsVisible=rotationHint.Text.Length!=0;
        if(!hasScreen)return;
        var screen=activeDisplay!;
        save.IsEnabled=idle && ValidAxes && !TurnPending;
        loadSplitDraft.IsVisible=!ScreenDirty && SavedEditorDraft() is {} local && originalPlan?.SameLayout(local)!=true;loadSplitDraft.IsEnabled=idle && !TurnPending;
        resetPreview.Content=!ScreenDirty && fileDraft!=null ? T("清除草稿","Discard draft") : T("还原修改","Reset edits");
        resetPreview.IsEnabled=idle && (ScreenDirty||fileDraft!=null) && !MissingScreen;
        undoGrid.IsVisible=undoPlan!=null;undoGrid.IsEnabled=idle && ValidAxes;
        scopeSelector.IsVisible=CanShare && !Whole;
        privateScope.IsEnabled=sharedScope.IsEnabled=idle && !MissingScreen && !ChangeRequested;
        SyncScopeChoice();
        QueueScreenDraft();
        applySplitPlan.IsEnabled=idle && CanSubmit(ChangeKind.Layout);
        applySplitPlan.Content=ChangeRequested?T("等待确认","Pending"):Occupied&&device?.Config?.LayoutApproval==true?T("请求更改","Request change"):T("应用","Apply");
        playbackRate.IsEnabled=!Whole;canvas.IsEnabled=ValidAxes;columnCount.IsEnabled=rowCount.IsEnabled=ValidAxes;
        var chosen=plan!.Slots.Count(s=>s.Selected);
        uncheckRegions.IsVisible=plan.Slots.Length>2;uncheckRegions.IsEnabled=chosen>0;
        var capacity=device?.Config is {RegionCapacity:>0} cfg?cfg.RegionCapacity:2;
        zoneUsage.Text=Whole?T("整屏输出","Whole screen"):T($"已启用 {chosen}/{plan.Slots.Length} 区 · 最多同时 {capacity} 路",$"{chosen}/{plan.Slots.Length} enabled · Up to {capacity} streams");
        zoneUsage.Foreground=validForPlayback?MutedBrush:WarningBrush;
        var current=originalPlan==null?"—":LayoutName(originalPlan);
        var preview=LayoutName(plan);
        previewTitle.Text=PortName(screen)+" · "+(ScreenDirty?T($"预览 {preview}　当前 {current}",$"Preview {preview} · Current {current}"):T("当前 ","Current ")+current);
        previewHelp.Text=highlighted.Count==0?T("拖动分隔线 · 点选区域可合并","Drag dividers or select regions to merge"):
            T($"已选中 {highlighted.Count} 区用于编辑",$"{highlighted.Count} selected for editing");
        for(int i=0;i<shapeButtons.Length;i++)
        {
            var index=customGrid?7:SplitLayoutPresets.Identify(plan);
            bool active=ShapePresets[i]==index || i==4 && !ShapePresets.Contains(index);
            SelectedButton(shapeButtons[i],active);
            if(shapeButtons[i].Content is StackPanel content)((TextBlock)content.Children[1]).Foreground=active?AccentBrush:MutedBrush;
        }
        if(ValidAxes && validForPlayback)
        {
            var pendingSelf=ChangeRequested && device?.Config?.Changes?.Any(c=>c.Connector==activeDisplay?.Connector && c.State=="pending" && c.Requester && c.Participant && !c.Voted)==true;
            if(TurnPending)Message(T("请先在上方点击「试用 15 秒」并保留方向，再应用分屏。","Click Try for 15s above and keep the orientation before applying regions."));
            else if(stale)Message(T("请先核对新的接收端设置。","Review the latest settings first."),true);
            else if(device?.Online!=true)Message(T("离线预览，修改会自动保留在本机。","Offline preview. Edits are auto-saved on this PC."));
            else if(pendingSelf)Message(T("请在顶部横幅中选择重连区域并点击「应用并重连」。","Choose regions in the top banner above and click Apply & reconnect."));
            else if(ChangeRequested)Message(T("等待使用方确认，原画面保持连接。","Waiting for approval. Streams stay connected."));
            else if(Occupied && device.Config?.LayoutApproval==true)Message(!Whole&&!sharedLayout?T("其他电脑使用中，不能改为独占。","Cannot reserve a display used by another PC."):T("需要当前使用方同意后才能更改。","Current users must approve this change."),true);
            else if(Occupied)Message(T("其他电脑使用中，空闲后再应用。","In use by another PC. Apply when free."),true);
            else if(device.Sleeping)Message(T("接收端待机中，唤醒后可应用。","Wake the receiver to apply changes."),true);
            else if(LocalRoutes>0 && device.Config?.LayoutApproval==true)Message(T($"本机正在使用 {LocalRoutes} 路，确认前不会中断。",$"{LocalRoutes} local streams stay active until confirmed."));
            else if(LocalRoutes>0)Message(T("旧接收端需要先释放此屏。","Release this display first on older receivers."));
            else if(!Whole&&!device.SplitPlayback)Message(T("接收端不支持分屏播放，修改已自动暂存到本机。","Receiver supports full display only. Edits are auto-saved locally."),true);
            else if(!ScreenDirty)Message(T("当前布局已生效。","Current layout is active."));
            else if(Whole)Message(T("恢复整屏会移除原分区。","Restoring the display removes its regions."));
            else if(CanShare)Message(sharedLayout?T("已配对电脑可连接空闲区。","Paired PCs can connect to free regions."):
                T("此屏仅本机可用，其他电脑无法连接。","Reserved for this PC. Other PCs cannot connect."));
            else Message(T("仅更新本机方案，连接时生效。","Updates this PC’s plan for the next connection."));
        }
    }

    string PortName(DisplayInfo screen)=>screen.Connector switch{"primary"=>T("内置屏","Built-in"),"preview"=>T("预览","Preview"),_=>screen.Connector};
    string LayoutName(DisplaySplitPlan layout)
    {
        if(layout.Slots.Length==1)return T("整屏","Full");
        if(layout.RowWeights.Length==1 && layout.ColumnWeights.Length==2)return T("左右 ","L/R ")+string.Join(':',layout.ColumnWeights);
        if(layout.ColumnWeights.Length==1 && layout.RowWeights.Length==2)return T("上下 ","Top/bottom ")+string.Join(':',layout.RowWeights);
        return T($"{layout.Slots.Length} 区",$"{layout.Slots.Length} regions");
    }
    void RenderPorts(DesktopReceiver? receiver)
    {
        var screens=(receiver?.Displays??[]).ToList();
        if(activeDisplay is {} original && screens.All(d=>!SameScreen(d,original)))screens.Insert(0,original);
        if(!portButtons.Keys.SequenceEqual(screens.Select(ScreenKey.From)))
        {
            ports.Children.Clear();portButtons.Clear();
            foreach(var screen in screens)
            {
                var key=ScreenKey.From(screen);var button=Action("",()=>{
                    var current=EditorReceiver?.Displays.FirstOrDefault(d=>ScreenKey.From(d)==key);
                    if(current!=null)SwitchScreen(current);return Task.CompletedTask;
                });
                button.Margin=new Thickness(0,0,6,2);button.FontSize=13;
                ports.Children.Add(button);portButtons.Add(key,button);
            }
        }
        foreach(var screen in screens)
        {
            var key=ScreenKey.From(screen);var button=portButtons[key];var active=activeDisplay!=null&&SameScreen(screen,activeDisplay);
            var busy=receiver?.Outputs.Any(item=>OnPanel(item,screen)&&InUse(item))==true;
            var pending=active?ScreenDirty:work.Screens.ContainsKey(key);
            var name=PortName(screen)+(active&&MissingScreen?T(" · 已拔出"," · Removed"):busy?T(" · 使用中"," · In use"):"")+(pending?T(" · 待应用"," · Edited"):"");
            if(!Equals(button.Content,name))button.Content=name;
            AutomationProperties.SetName(button,$"{name} · {Metric(screen.Current)}");ToolTip.SetTip(button,Metric(screen.Current));
            SelectedButton(button,active);button.IsTabStop=!active;
        }
    }
    void SetEditorResult(string? message,bool warning=false)
    {
        editorResult.Text=message;editorResult.IsVisible=!string.IsNullOrWhiteSpace(message);
        editorResult.Foreground=warning?WarningBrush:AccentBrush;
    }
    void CancelReview()
    {
        if(trialDecision!=null)return;
        pendingChange=null;
        foreach(var host in new[]{deviceNotice,turnNotice,layoutNotice}){host.Content=null;host.IsVisible=false;}
        layoutBar.IsVisible=activeDisplay!=null;
    }
    Border InlineConfirmation(Control message,Button cancel,Button confirm)
    {
        Primary(confirm);
        return new Border{Background=SelectedBrush,CornerRadius=new CornerRadius(10),Padding=new Thickness(10,8),
            Child=Pair(message,Line(cancel,confirm))};
    }
    DesktopCommand? MakeRequest(ChangeKind kind,DesktopReceiver receiver)
    {
        if(kind==ChangeKind.Device)
        {
            var chosenIdle = receiver.IdleSeconds != null && standby.SelectedIndex >= 0 ? IdleIntervals[standby.SelectedIndex] : (int?)null;
            if(receiver.Config==null && receiver.Tools?.LegacyPower==true)
                return new DesktopCommand("settings-idle",receiver.Address,receiver.Fingerprint,Number:chosenIdle);
            var idleChanged = chosenIdle != receiver.IdleSeconds;
            var newName = receiverName.Text?.Trim() ?? "";
            var nameChanged = newName != (receiver.Config?.Name ?? "");
            return ConfigCommand("config-save", receiver,
                number: idleChanged ? chosenIdle : null,
                name: nameChanged || !idleChanged ? newName : null);
        }
        if(kind==ChangeKind.ClearStale && activeDisplay!=null)return ConfigCommand("config-clear",receiver,activeDisplay);
        if(kind==ChangeKind.Direction)return ConfigCommand("config-trial",receiver,activeDisplay,previewAngle) with{Value=LocalRoutes>0};
        if(kind!=ChangeKind.Layout || activeDisplay==null || plan==null)return null;
        if(NeedApproval && receiver.Config?.LayoutApproval==true)
            return ConfigCommand("config-request",receiver,activeDisplay,layout:Whole?null:plan) with {Value=!Whole&&!sharedLayout};
        if(Whole && receiver.Config?.Layouts?.Any(item=>item.Plan.Matches(activeDisplay))==true)return ConfigCommand("config-clear",receiver,activeDisplay);
        if(!Whole && CanShare)return ConfigCommand(sharedLayout?"config-publish":"config-private",receiver,activeDisplay,layout:plan);
        return ConfigCommand("split-apply",receiver,activeDisplay,layout:plan);
    }
    Task ReviewChange(ChangeKind kind)
    {
        if(operation!=null||!CanSubmit(kind)||EditorReceiver is not {} receiver)return Task.CompletedTask;
        CancelReview();SetEditorResult(null);
        var review=new Review(kind,MakeRequest(kind,receiver),LocalRoutes,Occupied,LayoutRouteKey);pendingChange=review;
        if(kind==ChangeKind.Layout && review.Command?.Action=="config-request" && !Occupied)return SubmitChangeAsync(review);
        var host=kind switch{ChangeKind.Device=>deviceNotice,ChangeKind.Layout=>layoutNotice,_=>turnNotice};
        string description=kind switch{
            ChangeKind.Device when receiver.Config==null=>T("更新这台设备的闲置熄屏时间？","Update standby on this receiver?"),
            ChangeKind.Device=>T("只同步名称和熄屏时间，分屏预览保持不变。","Sync name and standby only. The preview stays local."),
            ChangeKind.ClearStale=>T($"清除 {PortName(activeDisplay!)} 上遗留的旧显示器分区布局？",$"Clear the stale split layout left on {PortName(activeDisplay!)}?"),
            ChangeKind.Reload=>T("放弃本页编辑并读取最新设置？已保存的草稿会保留。","Discard current edits and reload? Saved drafts are kept."),
            ChangeKind.Direction when review.LocalRoutes>0=>T($"暂停本机 {review.LocalRoutes} 路试转，结束后恢复。",$"Pause {review.LocalRoutes} local streams for the trial, then reconnect."),
            ChangeKind.Direction=>T("试用 15 秒，未确认自动恢复原方向。","Try for 15 seconds. Reverts unless confirmed."),
            _=>PortName(activeDisplay!)+" · "+LayoutName(originalPlan!)+" → "+LayoutName(plan!)+T("。 ",". ")+(review.Command!.Action switch{
                "config-request"=>T("将向使用方请求更改。全部同意前不会中断画面。","Ask current users. Streams continue until everyone agrees."),
                "config-publish"=>T("同步至所有配对电脑。空闲区可以直接连接。","Sync to paired PCs. Free regions are available immediately."),
                "config-private"=>T("仅本机可用，其他电脑将看到此屏已保留。","Reserve this display for this PC. Other PCs cannot use it."),
                "config-clear"=>T("所有已配对电脑都将失去原分区。","Remove these regions for every paired PC."),
                _=>T("修改本机默认方案，连接时生效。","Change this PC’s plan for the next connection.")})};
        var cancel=Action(T("取消","Cancel"),()=>{CancelReview();UpdateEditorActions();return Task.CompletedTask;});
        var confirm=Action(kind switch{ChangeKind.Device=>T("确认保存","Save"),ChangeKind.ClearStale=>T("确认清除","Clear"),ChangeKind.Direction=>T("开始试转","Start trial"),ChangeKind.Reload=>T("读取最新","Reload"),
            _ when review.Command?.Action=="config-request"=>T("发送请求","Send request"),_=>T("确认应用","Apply")},()=>SubmitChangeAsync(review));
        host.Content=InlineConfirmation(Hint(description),cancel,confirm);host.IsVisible=true;
        if(kind==ChangeKind.Layout)layoutBar.IsVisible=false;
        var initialFocus=kind==ChangeKind.Device?confirm:cancel;
        Dispatcher.UIThread.Post(()=>{if(pendingChange==review)initialFocus.Focus();},DispatcherPriority.Loaded);
        return Task.CompletedTask;
    }

    async Task SubmitChangeAsync(Review review)
    {
        if(operation!=null || pendingChange!=review)return;
        CancelReview();
        if(review.Kind==ChangeKind.Reload){ReloadEditor();return;}
        if(windowsSession is not {} session || EditorReceiver is not {} receiver || review.Command is not {} request)return;
        if(!CanSubmit(review.Kind)||MakeRequest(review.Kind,receiver)!=request || review.Kind==ChangeKind.Direction && review.LocalRoutes!=LocalRoutes ||
            review.Kind==ChangeKind.Layout && (review.Routes!=LayoutRouteKey || review.Occupied!=Occupied))
        {SetEditorResult(T("状态已变化，请重新核对。","Status changed. Review again."),true);return;}
        writingEditor=true;
        try
        {
            await RunOperation(async()=>{
                SetEditorResult(T("正在等待接收端确认…","Waiting for receiver…"));
                var reply=await session.SendAsync(request);
                if(request.Action=="config-request")
                {
                    ApplyDashboardReply(reply);SetEditorResult(null);return;
                }
                var kept=false;
                if(review.Kind==ChangeKind.Direction)
                {
                    if(reply.Trial is not {} trial)throw new InvalidOperationException(T("未收到试转确认。","Missing orientation trial response."));
                    kept=await WaitForDirectionAsync(trial.Seconds);
                    if(closing)
                    {
                        try
                        {
                            using var revertDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                            await session.SendAsync(ConfigCommand("config-revert",receiver,trial:trial.TrialId),revertDeadline.Token);
                        }
                        catch(Exception error) when(error is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException) { }
                        return;
                    }
                    reply=await session.SendAsync(ConfigCommand(kept?"config-confirm":"config-revert",receiver,trial:trial.TrialId));
                }
                AcceptEditorReply(reply,review.Kind,kept);
            });
        }
        finally{writingEditor=false;RefreshOpenConfiguration();}
    }

    void AcceptEditorReply(DesktopReply reply,ChangeKind kind,bool kept)
    {
        CacheEditor();var old=basis;var screen=activeDisplay;
        var next=reply.Receivers?.FirstOrDefault(item=>item.Fingerprint==old?.Fingerprint && item.DeviceId==old.DeviceId);
        if(next==null)throw new InvalidOperationException(T("未收到原接收端的状态。","Missing response from the original receiver."));
        var fresh=next.Displays.FirstOrDefault(d=>screen!=null && SameScreen(d,screen));
        if(kind==ChangeKind.Layout && screen!=null)
        {
            var effective=CurrentLayout(next,screen,out var shared);
            if(fresh==null || plan==null || (Whole?effective.Slots.Length!=1:!plan.SameLayout(effective)||sharedLayout!=shared))
            {
                ApplyDashboardReply(reply);staleEditor=true;
                throw new InvalidOperationException(T("接收端的布局与预览不同，请核对最新设置。","The reported layout differs from the preview. Review the latest settings."));
            }
        }
        if(kind==ChangeKind.Direction && screen!=null)
        {
            var expected=kept?previewAngle:screen.Rotation;var expectedMode=PreviewMode(screen,expected);
            if(fresh==null || fresh.Rotation!=expected || fresh.Current.Width!=expectedMode.Width || fresh.Current.Height!=expectedMode.Height || next.Config?.Rotating!=null)
            {
                ApplyDashboardReply(reply);staleEditor=true;
                throw new InvalidOperationException(T("未确认目标屏的方向和尺寸，请核对最新状态。","Verify the display orientation and size before continuing."));
            }
        }
        if(kind==ChangeKind.Device){work.Name=null;work.Idle=null;work.Version=null;}
        else if(work.Version!=null)work.Version=EditVersion.Of(next);
        if(screen!=null && kind==ChangeKind.Layout){DiscardScreenDraft();work.Screens.Remove(ScreenKey.From(screen));}
        if(screen!=null && fresh!=null && kind==ChangeKind.Direction && plan!=null)
        {
            var rotated=plan.Rotate(fresh.Rotation-previewAngle);
            work.Screens[ScreenKey.From(screen)]=new(fresh,rotated,fresh.Rotation,sharedLayout,EditVersion.Of(next),
                string.Join(':',rotated.ColumnWeights),string.Join(':',rotated.RowWeights),true,true,false,[],null);
        }
        // Carry over unrelated edits only if their base screen and published layout stayed identical.
        foreach(var (key,edit) in work.Screens.ToArray())
        {
            var match=next.Displays.FirstOrDefault(d=>ScreenKey.From(d)==key);
            if(edit.Version!=EditVersion.Of(old) || match==null || match.Current!=edit.Screen.Current || match.Rotation!=edit.Screen.Rotation)continue;
            if(CurrentLayout(old,match,out var wasShared).SameLayout(CurrentLayout(next,match,out var nowShared)) && wasShared==nowShared)
                work.Screens[key]=edit with{Version=EditVersion.Of(next)};
        }
        ApplyDashboardReply(reply);basis=next;LoadDeviceFields(true);LoadEditorScreen(fresh??screen);
        SetEditorResult(kind switch{
            ChangeKind.Device=>T("设备信息已同步，分屏编辑已保留。","Device settings synced. Display edits retained."),
            ChangeKind.ClearStale=>T("已清除旧显示器遗留的分区布局。","Cleared the stale split layout."),
            ChangeKind.Direction when kept=>T("方向已保留。","Orientation saved."),
            ChangeKind.Direction=>T("已恢复原方向。","Original orientation restored."),
            _ when sharedLayout=>T("布局已同步。请在「显示器」中选择要使用的分区。","Layout synced. Choose regions in Displays."),
            _=>T("布局已更新，连接时生效。","Layout updated for the next connection.")});
    }

    async Task<bool> WaitForDirectionAsync(int seconds)
    {
        var trialText=Label(13,AccentBrush,true);
        var decision=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        trialDecision=decision;
        var targetContext=activeDisplay is {} d?$"{PortName(d)} · {AngleLabel(d,previewAngle)} · ":"";
        var deadline=Environment.TickCount64+Math.Max(1,seconds)*1000L;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(200)};
        void Tick(){var left=Math.Max(0,(deadline-Environment.TickCount64+999)/1000);trialText.Text=targetContext+T($"{left} 秒后恢复原方向。",$"Reverting in {left}s.");if(left<=0)decision.TrySetResult(false);}
        var keep=Action(T("保留方向","Keep orientation"),()=>{decision.TrySetResult(Environment.TickCount64<deadline);return Task.CompletedTask;});
        var revert=Action(T("恢复原方向","Revert"),()=>{decision.TrySetResult(false);return Task.CompletedTask;});
        SetEditorResult(null);turnNotice.Content=InlineConfirmation(trialText,revert,keep);turnNotice.IsVisible=true;
        UpdateEditorActions();timer.Tick+=(_,_)=>Tick();Tick();timer.Start();
        Dispatcher.UIThread.Post(()=>{if(trialDecision==decision)revert.Focus();},DispatcherPriority.Loaded);
        try{return await decision.Task;}
        finally{timer.Stop();trialDecision=null;turnNotice.Content=null;turnNotice.IsVisible=false;UpdateEditorActions();}
    }
}
