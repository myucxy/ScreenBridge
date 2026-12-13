using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly StackPanel changeBar=new(){Spacing=4,IsVisible=false};
    readonly HashSet<string> acceptedChanges=new(StringComparer.Ordinal),handledChanges=new(StringComparer.Ordinal),dismissedChanges=new(StringComparer.Ordinal),notifiedChanges=new(StringComparer.Ordinal);
    readonly Dictionary<string,HashSet<string>> restoreChoices=new();
    readonly Dictionary<string,TextBlock> countdownLabels=new(StringComparer.Ordinal);
    string? changeViewKey;
    bool resumingPanel;

    string FriendlyRegionKey(DesktopReceiver device, string connector, string key)
    {
        if (key == connector) return T("整屏", "Full display");
        var siblings = (device.Published ?? device.SplitDisplays ?? [])
            .Where(d => d.Parent == connector)
            .OrderBy(d => d.Y).ThenBy(d => d.X).ToArray();
        var idx = Array.FindIndex(siblings, d => d.Connector == key);
        if (idx >= 0)
        {
            if (siblings.Length == 2)
                return siblings[0].Y == siblings[1].Y
                    ? (idx == 0 ? T("左区", "Left") : T("右区", "Right"))
                    : (idx == 0 ? T("上区", "Top") : T("下区", "Bottom"));
            return T($"分区 {idx + 1}", $"Region {idx + 1}");
        }
        return T("原分区", "previous region");
    }

    string ChangeText(DesktopReceiver device,LayoutChange change)
    {
        var config=device.Config!;
        var label=(string.IsNullOrWhiteSpace(config.Name)?device.Address:config.Name)+" · "+change.Connector;
        if(change.State!="pending")return label+" · "+(change.State switch{
            "applied"=>T("布局已同步","Layout synced"),"expired"=>T("确认超时，未更改","Timed out. No changes"),
            "rejected"=>T("使用方已拒绝","Declined by a user"),"cancelled"=>T("已取消请求","Request cancelled"),
            "capacity"=>T("接收端资源不足，保留原布局","Capacity exceeded. Previous layout kept"),
            "failed"=>T("保存失败，保留原布局","Save failed. Previous layout kept"),_=>T("屏幕状态已变化，请重新核对","Display changed. Review again")});
        var target=change.Plan==null?T("整屏","Full display"):LayoutName(change.Plan);
        if(change.Private)target+=T(" · 仅本机使用"," · Exclusive");
        var text=label+" · "+(change.Requester?T("更改为 ","Change to "):T("另一台电脑请求更改为 ","Another PC requests "))+target;
        if(!change.Participant||change.Voted)return text+T($"。等待 {change.Remaining} 台电脑确认，当前连接保持。",$". Waiting for {change.Remaining} PC(s). Streams stay connected.");
        var before=change.Previous?.Length??0;var after=change.Resume?.Length??0;
        var detail="";
        if(change.Plan is {} next && device.Displays.FirstOrDefault(d=>d.Connector==change.Connector) is {} screen)
        {
            try
            {
                var sizes=next.Calculate(screen.Current).Where(z=>z.Selected && (change.Resume??[]).Contains(change.Connector+"~"+z.Id));
                detail=string.Join("、",sizes.Select(z=>$"{z.Width} × {z.Height}"));
            }
            catch(ArgumentException){return text+T("。请拒绝并重新核对布局。",". Decline and review the layout.");}
        }
        var lost=(change.Previous??[]).Where(key=>!(change.Resume??[]).Contains(key))
            .Select(key=>FriendlyRegionKey(device,change.Connector,key)).Distinct().ToArray();
        var removed=lost.Length>0 && after<before?T($"，移除 {string.Join("、",lost)}",$", remove {string.Join(", ",lost)}"):"";
        return text+T($"。同意后中断本机 {before} 路{removed}，重连 {after} 路。",$". Interrupt {before} local stream(s){removed}, reconnect {after}. ")+detail;
    }

    readonly Dictionary<string, long> resumeRetryAfter = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> resumeAttempts = new(StringComparer.Ordinal);
    void RenderLayoutChanges()
    {
        var changes=inventory.Values.Where(d=>d.Online && d.Config?.LayoutApproval==true)
            .SelectMany(d=>(d.Config!.Changes??[]).Select(c=>(device:d,change:c))).ToArray();
        if(changes.Length==0 && changeViewKey=="")return;
        var nowMs = Environment.TickCount64;
        foreach(var (device,change) in changes)
        {
            if(change.State=="applied" && change.Participant && change.Voted && !handledChanges.Contains(change.Id) &&
               resumeAttempts.GetValueOrDefault(change.Id) < 3 && resumeRetryAfter.GetValueOrDefault(change.Id) <= nowMs)
                Dispatcher.UIThread.Post(()=>_ = ResumeApprovedPanel(device,change), DispatcherPriority.Background);
            if(change.State=="pending" && change.Participant && !change.Voted && notifiedChanges.Add(change.Id) &&
               !DashboardLab && !LayoutLab && (!IsVisible || WindowState==WindowState.Minimized))
                ShowDesktopWindow();
        }
        var visible=changes.Where(item=>!dismissedChanges.Contains(item.change.Id)).OrderByDescending(item=>item.change.State=="pending").ToArray();
        foreach(var (_,change) in visible)
        {
            if(change.State=="pending" && countdownLabels.TryGetValue(change.Id,out var countdown))
                countdown.Text=change.Seconds>0?T($"剩余 {change.Seconds} 秒",$"{change.Seconds}s left"):"";
        }
        var key=string.Join('|',visible.Select(v=>$"{v.device.Fingerprint}:{v.change.Id}:{v.change.State}:{v.change.Remaining}:{v.change.Voted}"));
        if(key==changeViewKey)return;
        var known=inventory.Values.SelectMany(d=>d.Config?.Changes??[]).Select(c=>c.Id).ToHashSet();
        dismissedChanges.IntersectWith(known);handledChanges.IntersectWith(known);acceptedChanges.IntersectWith(known);notifiedChanges.IntersectWith(known);
        foreach(var old in restoreChoices.Keys.Where(k=>!known.Contains(k)).ToArray())restoreChoices.Remove(old);
        foreach(var old in resumeRetryAfter.Keys.Where(k=>!known.Contains(k)).ToArray())resumeRetryAfter.Remove(old);
        foreach(var old in resumeAttempts.Keys.Where(k=>!known.Contains(k)).ToArray())resumeAttempts.Remove(old);
        countdownLabels.Clear();
        changeViewKey=key;changeBar.Children.Clear();changeBar.IsVisible=visible.Length>0;
        if(desktopTray!=null)desktopTray.ToolTipText=visible.Any(v=>v.change is {State:"pending",Participant:true,Voted:false})?T("屏桥 · 有分屏更改等待确认","ScreenBridge · Layout approval requested"):Title;
        Button? focusApprove=null;
        foreach(var (device,change) in visible)
        {
            var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,VerticalAlignment=VerticalAlignment.Center};
            var message=Hint(ChangeText(device,change));message.Foreground=TextBrush;message.VerticalAlignment=VerticalAlignment.Center;
            var description=new StackPanel{Spacing=2,Children={message}};
            if(change.State=="pending")
            {
                var countdown=Small(change.Seconds>0?T($"剩余 {change.Seconds} 秒",$"{change.Seconds}s left"):"");
                countdownLabels[change.Id]=countdown;
                description.Children.Add(countdown);
                if(change.Requester || change.Participant)
                    buttons.Children.Add(Action(change.Requester?T("取消请求","Cancel request"):T("拒绝","Decline"),()=>ReplyToLayout(device,change,change.Requester?"cancel":"reject")));
                if(change.Participant&&!change.Voted)
                {
                    if(!restoreChoices.TryGetValue(change.Id,out var selected))restoreChoices[change.Id]=selected=new(change.Resume??[],StringComparer.Ordinal);
                    var approve=Action("",()=>ReplyToLayout(device,change,"approve",selected.ToArray()));Primary(approve);buttons.Children.Add(approve);
                    if(change.Requester && focusApprove is null)focusApprove=approve;
                    void UpdateSelection()
                    {
                        approve.Content=selected.Count==0?T("同意并断开","Allow disconnect"):change.Requester?T("应用并重连","Apply & reconnect"):T("同意并重连","Allow & reconnect");
                        approve.IsEnabled=selected.Count<=device.Config!.RegionCapacity;
                        message.Text=approve.IsEnabled?ChangeText(device,change with{Resume=selected.ToArray()}):T($"最多同时使用 {device.Config.RegionCapacity} 路，请减少重连区域。",$"Select up to {device.Config.RegionCapacity} streams to restore.");
                    }
                    if(change.Choices is {Length:>1} && change.Plan is {} proposal)
                    {
                        var choices=new WrapPanel();choices.Children.Add(Small(T("重连区域　","Reconnect  ")));
                        var parent=device.Displays.FirstOrDefault(d=>d.Connector==change.Connector);
                        SplitRegion[] regions=[];
                        if(parent!=null)
                        {
                            try { regions=proposal.Calculate(parent.Current).OrderBy(z=>z.Y).ThenBy(z=>z.X).ToArray(); }
                            catch(ArgumentException) { regions=[]; }
                        }
                        for(int i=0;i<regions.Length;i++)
                        {
                            var region=regions[i];var keyName=change.Connector+"~"+region.Id;
                            if(!change.Choices.Contains(keyName))continue;
                            var check=new CheckBox{Content=RegionName(regions,region,i),IsChecked=selected.Contains(keyName),Margin=new Thickness(0,0,12,0),MinHeight=24};
                            check.IsCheckedChanged+=(_,_)=>{if(check.IsChecked==true)selected.Add(keyName);else selected.Remove(keyName);UpdateSelection();};
                            choices.Children.Add(check);
                        }
                        description.Children.Add(choices);
                    }
                    UpdateSelection();
                }
            }
            else buttons.Children.Add(Action(T("知道了","Dismiss"),()=>{dismissedChanges.Add(change.Id);RenderLayoutChanges();return Task.CompletedTask;}));
            changeBar.Children.Add(new Border{Background=SelectedBrush,Padding=new Thickness(12,8),Child=Pair(description,buttons,12)});
        }
        if(focusApprove is not null && !DashboardLab)
            Dispatcher.UIThread.Post(()=>{if(focusApprove.IsEffectivelyVisible)focusApprove.Focus();},DispatcherPriority.Loaded);
    }
    async Task ReplyToLayout(DesktopReceiver device,LayoutChange change,string choice,string[]? resume=null)
    {
        if(operation!=null||windowsSession is not {} session||closing)return;
        await RunOperation(async()=>{
            var reply=await session.SendAsync(ConfigCommand("config-"+choice,device) with {RowKey=change.Id,Connector=change.Connector,RowKeys=resume});
            if(choice=="approve")acceptedChanges.Add(change.Id);
            ApplyDashboardReply(reply);
        });
    }
    async Task ResumeApprovedPanel(DesktopReceiver device,LayoutChange change)
    {
        if(operation!=null||resumingPanel||windowsSession is not {} session||closing||handledChanges.Contains(change.Id))return;
        if(!inventory.Values.Any(d=>d.Fingerprint==device.Fingerprint && d.Config?.Changes?.Any(c=>c.Id==change.Id && c.State=="applied")==true))return;
        resumingPanel=true;
        var succeeded = false;
        try
        {
            await RunOperation(async()=>{
                ShowOperationMessage(T("布局已生效，正在恢复受影响的画面…","Layout applied. Restoring affected displays…"));
                var reply=await session.SendAsync(ConfigCommand("config-resume",device) with {RowKey=change.Id,Connector=change.Connector});
                succeeded = true;
                handledChanges.Add(change.Id);
                acceptedChanges.Remove(change.Id);
                resumeRetryAfter.Remove(change.Id);
                resumeAttempts.Remove(change.Id);
                ApplyDashboardReply(reply);
                if(editingReceiver && selected?.Fingerprint==device.Fingerprint && activeDisplay?.Connector==change.Connector &&
                    !DeviceDirty && plan!=null && (change.Plan==null?Whole:plan.SameLayout(change.Plan) && sharedLayout!=change.Private))
                {DiscardScreenDraft();ReloadEditor();}
            });
        }
        finally
        {
            if (!succeeded && !handledChanges.Contains(change.Id))
            {
                var attempts = resumeAttempts.GetValueOrDefault(change.Id) + 1;
                resumeAttempts[change.Id] = attempts;
                resumeRetryAfter[change.Id] = Environment.TickCount64 + 5_000L * attempts;
            }
            resumingPanel=false;
        }
    }
}
