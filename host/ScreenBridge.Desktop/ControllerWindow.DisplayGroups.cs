using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    sealed record DisplayRoute(DesktopDisplayRow Row,DisplayInfo? Display,DesktopOutput? Output,string Label,bool Confirmed);
    sealed record DisplayGroup(string Id,ReceiverEntry? Entry,DesktopReceiver? Receiver,DisplayInfo? Panel,DesktopDisplayRow[] Rows,DisplayRoute[] Routes)
    {
        internal bool Split=>Routes.Any(route=>route.Display?.Parent!=null);
        internal int Live=>Routes.Count(route=>route.Confirmed);
        internal int Selected=>Panel is null && Rows[0].Checked ? Math.Max(1,Receiver?.SavedCount??0) : Routes.Count(route=>route.Row.Checked);
        internal bool Attention=>Rows.Any(row=>row.Attention) || Routes.Any(route=>route.Output is {Retryable:true} or {Occupied:true} or {Error:{Length:>0}});
        internal bool Matches(DisplayFilter filter)=>filter switch {
            DisplayFilter.Connected=>Live>0, DisplayFilter.Available=>Routes.Any(route=>route.Row.Available && route.Row.Checkable && !route.Confirmed &&
                route.Output is not ({Occupied:true} or {Retryable:true} or {Local:true,State:"starting" or "rendering_unverified" or "video_pairing"})),
            DisplayFilter.Attention=>Attention,_=>true};
    }
    sealed class DisplayRowView(CheckBox box,DesktopDisplayRow model)
    {
        internal CheckBox Box {get;}=box;
        internal DesktopDisplayRow Model {get;set;}=model;
    }
    sealed class RouteView
    {
        internal readonly TextBlock Name=Label(13,TextBrush,true),Size=Label(13,MutedBrush),Status=Label(12);
        internal readonly Button Action=new();
        internal readonly CheckBox Box=new(){MinWidth=24,MinHeight=24};
    }
    sealed class GroupView(DisplayGroup model)
    {
        internal DisplayGroup Model=model;
        internal readonly CheckBox Box=new(){MinWidth=24,MinHeight=24};
        internal readonly TextBlock Name=Label(15,TextBrush,true),Meta=Small(""),Size=Small(""),Status=Label(12,AccentBrush,true);
        internal readonly Button Details=new(),Remedy=new(),ViewDevice=new();
        internal readonly TextBlock Detail=new(){TextWrapping=TextWrapping.Wrap,Foreground=MutedBrush,FontSize=13};
        internal readonly TextBlock Issue=new(){TextWrapping=TextWrapping.Wrap,Foreground=WarningBrush,FontSize=13};
        internal readonly Border Frame=new(){CornerRadius=new CornerRadius(11),Padding=new Thickness(11,10),BorderThickness=new Thickness(1)};
        internal readonly Border Badge=new(){Padding=new Thickness(8,3),CornerRadius=new CornerRadius(10),HorizontalAlignment=HorizontalAlignment.Right};
        internal readonly List<RouteView> Children=[];
    }
    readonly Dictionary<string,GroupView> groupsShown=new(StringComparer.Ordinal);
    DisplayGroup[] groups=[];
    readonly StackPanel emptyPanel=new(){Spacing=12,Margin=new Thickness(12,30),HorizontalAlignment=HorizontalAlignment.Center};
    readonly TextBlock emptyTitle=Section(""),emptyHint=new(){Foreground=MutedBrush,TextWrapping=TextWrapping.Wrap,MaxWidth=380};
    readonly Button emptyAction=new();

    DisplayGroup[] GroupDisplays(DesktopDisplayRow[] rows)
    {
        return rows.GroupBy(row=>(row.Address,row.Fingerprint,Panel:row.Display?.Parent??row.Display?.Connector??row.Key)).Select(group=>{
            var entry=devices.FirstOrDefault(item=>item.Address==group.Key.Address && item.Fingerprint==group.Key.Fingerprint);
            var receiver=entry is null?null:inventory.GetValueOrDefault(entry.Id);
            var panel=receiver?.Displays.FirstOrDefault(display=>display.Connector==group.Key.Panel)??group.First().Display;
            var members=group.OrderBy(item=>item.Display?.Y).ThenBy(item=>item.Display?.X).ToArray();
            var legacy=members.Length==1 && members[0].Display is {Parent:null} && receiver?.Published?.Any(item=>item.Parent==group.Key.Panel)!=true
                ?receiver?.SplitDisplays?.Where(item=>item.Parent==group.Key.Panel).OrderBy(item=>item.Y).ThenBy(item=>item.X).ToArray():null;
            var regions=legacy is {Length:>0}?legacy:members.Select(item=>item.Display).ToArray();
            var routes=regions.Select((display,index)=>{
                var row=members.Length==1?members[0]:members[index];
                var output=receiver?.Outputs.FirstOrDefault(item=>item.Connector==display?.Connector);
                var label=display?.Parent==null?row.DisplayLabel:regions.Length==2 && regions[0]?.X==regions[1]?.X?
                    (index==0?T("上区","Top"):T("下区","Bottom")):regions.Length==2 && regions[0]?.Y==regions[1]?.Y?
                    (index==0?T("左区","Left"):T("右区","Right")):T($"分区 {index+1}",$"Region {index+1}");
                var confirmed=receiver is {Online:true,Sleeping:false} && (output?.Confirmed??(regions.Length==1 && row.Running));
                return new DisplayRoute(row,display,output,label,confirmed);
            }).ToArray();
            return new DisplayGroup($"{group.Key.Fingerprint}|{group.Key.Address}|{group.Key.Panel}",entry,receiver,panel,members,routes);
        }).ToArray();
    }

    static string Metric(Mode? mode,bool rate=true)=>mode is {Width:>0,Height:>0}?$"{mode.Width} × {mode.Height}"+(rate && mode.Rate>0?$" · {mode.Rate:0.##} Hz":""):"—";
    (string Text,IBrush Brush) RouteState(DisplayGroup group,DisplayRoute route)
    {
        if(group.Receiver?.Online!=true || route.Row.Action=="repair")return (route.Row.Status,MutedBrush);
        if(route.Output?.Occupied==true)return (T("其他电脑使用中","In use by another PC"),WarningBrush);
        if(Retrying(route))return (T("正在重试…","Retrying…"),BlueBrush);
        if(route.Row.SessionOverride=="released")return (T("已释放 · 方案保留","Released · Saved"),MutedBrush);
        if(group.Receiver.Sleeping && group.Receiver.Requested)return (T("跟随系统待机","Standby"),MutedBrush);
        if(route.Confirmed && route.Row.SessionOverride=="temporary")return (T("临时连接","Temporary"),BlueBrush);
        if(route.Confirmed)return (T("已连接","Connected"),AccentBrush);
        if(route.Output is {Retryable:true} or {Error:{Length:>0}})return (T("连接失败","Failed"),DangerBrush);
        if(route.Output?.State=="rendering_unverified")return (T("待确认画面","Picture pending"),WarningBrush);
        if(route.Output?.State is "starting" or "video_pairing")return (T("正在连接","Connecting"),BlueBrush);
        if(route.Output?.State=="streaming" && route.Output.Local==false)return (T("等待本机确认","Pending"),MutedBrush);
        if(group.Split && route.Display?.RegionId==null)return (T("未连接","Idle"),MutedBrush);
        return (route.Row.Status,route.Row.Attention?WarningBrush:MutedBrush);
    }

    void RenderRows(DesktopDisplayRow[] rows)=>RenderGroups(GroupDisplays(rows));
    void RenderGroups(DisplayGroup[] visible)
    {
        renderingDashboard=true;
        try
        {
            displayedRows.Clear();
            foreach(var stale in groupsShown.Keys.Except(visible.Select(item=>item.Id)).ToArray())
            {displayRows.Children.Remove(groupsShown[stale].Frame);groupsShown.Remove(stale);}
            if(visible.Length==0)
            {
                var first=!devices.Any(item=>item.Paired);
                var booting=first && OperatingSystem.IsWindows() && !DashboardLab && !LayoutLab && !hostInitialized;
                var noDisplaysOnDevice=!first && receiverFilter!=null && displayFilter==DisplayFilter.All;
                emptyTitle.Text=booting?T("正在读取已配对接收端…","Loading paired receivers…"):
                    first?T("把另一块屏幕接到这台电脑","Add another display to this PC"):
                    noDisplaysOnDevice?T("此接收端暂未检测到显示器","No displays detected on this receiver"):
                    displayFilter==DisplayFilter.Attention?T("当前没有需要处理的显示器","No displays need attention"):
                    T("当前没有符合条件的显示器","No matching displays");
                emptyHint.Text=booting?T("正在连接 Windows 后台服务，请稍候。","Connecting to the Windows host service…"):
                    first?T("打开接收端，让两台设备接入同一局域网，再输入等待页上的 IP 和配对码。","Open the receiver on the same network. Enter its IP and pairing code."):
                    noDisplaysOnDevice?T("请确认接收端已接入显示器并处于在线状态，然后点击刷新。","Make sure a display is connected to this receiver and click Refresh."):
                    T("筛选不会改变当前连接和已保存的方案。","Filters keep current connections and the saved plan unchanged.");
                emptyAction.IsVisible=!booting;
                emptyAction.Content=first?T("＋ 添加接收端","＋ Add receiver"):
                    noDisplaysOnDevice?T("刷新","Refresh"):
                    receiverFilter!=null?T("显示本设备全部","Show all on this device"):
                    T("查看全部显示器","Show all displays");
                if(!displayRows.Children.Contains(emptyPanel))displayRows.Children.Add(emptyPanel);
                return;
            }
            displayRows.Children.Remove(emptyPanel);
            for(var index=0;index<visible.Length;index++)
            {
                var group=visible[index];
                if(!groupsShown.TryGetValue(group.Id,out var view) || view.Children.Count!=(group.Split?group.Routes.Length:0) ||
                   !view.Model.Routes.Select(item=>(item.Row.Key,item.Display?.Connector,item.Display?.RegionId)).SequenceEqual(group.Routes.Select(item=>(item.Row.Key,item.Display?.Connector,item.Display?.RegionId))))
                {
                    if(view!=null)displayRows.Children.Remove(view.Frame);
                    groupsShown[group.Id]=view=BuildGroup(group);
                }
                if(displayRows.Children.IndexOf(view.Frame)!=index){displayRows.Children.Remove(view.Frame);displayRows.Children.Insert(index,view.Frame);}
                UpdateGroup(view,group);
            }
        }
        finally{renderingDashboard=false;}
    }

    GroupView BuildGroup(DisplayGroup group)
    {
        var view=new GroupView(group);
        var body=new StackPanel{Spacing=7};view.Frame.Child=body;
        var header=new Grid{ColumnDefinitions=new ColumnDefinitions("24,34,*,Auto,Auto"),ColumnSpacing=8};
        Place(header,view.Box,0,0);
        Place(header,new Border{Background=Brush.Parse("#1C354D"),Width=34,Height=38,CornerRadius=new CornerRadius(9),Child=Symbol(group.Entry?.Platform??"desktop",23)},1,0);
        Place(header,new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center,Children={view.Name,view.Meta}},2,0);
        view.Size.HorizontalAlignment=HorizontalAlignment.Right;view.Status.MaxWidth=155;view.Badge.Child=view.Status;
        Place(header,new StackPanel{Spacing=3,Children={view.Badge,view.Size}},3,0);
        Quiet(view.Details);view.Details.Padding=new Thickness(6,4);
        Open(view.Details,"",()=>{detailKey=detailKey==group.Id?null:group.Id;RenderDashboard();return Task.CompletedTask;});
        Place(header,view.Details,4,0);body.Children.Add(header);
        view.Box.Click+=async (_,_)=>{
            if(renderingDashboard)return;
            var rows=view.Model.Rows;
            var select=rows.Any(row=>row.Checkable && row.Available && !row.Checked);
            await ChangeVisibleAsync(select,rows);RenderDashboard();
        };
        if(group.Split)
        {
            var regionRows=new StackPanel{Spacing=4};
            body.Children.Add(new Border{BorderBrush=OutlineBrush,BorderThickness=new Thickness(2,0,0,0),Padding=new Thickness(12,0,0,0),Margin=new Thickness(36,2,4,0),Child=regionRows});
            for(var i=0;i<group.Routes.Length;i++)
            {
                var index=i;var child=new RouteView();view.Children.Add(child);
                var row=new Grid{ColumnDefinitions=new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),ColumnSpacing=9,MinHeight=24};
                child.Box.IsVisible=group.Routes[i].Display?.RegionId!=null;
                child.Box.Click+=async (_,_)=>{
                    if(renderingDashboard)return;
                    var item=view.Model.Routes[index].Row;
                    await ChangeVisibleAsync(!item.Checked,[item]);RenderDashboard();
                };
                child.Status.MaxWidth=145;child.Name.MinWidth=43;
                child.Action.FontSize=12;child.Action.Padding=new Thickness(8,3);child.Action.MinHeight=25;
                Open(child.Action,"",()=>RunRouteActionAsync(view.Model,view.Model.Routes[index]));
                Place(row,child.Box,0,0);Place(row,child.Name,1,0);Place(row,child.Size,2,0);Place(row,child.Status,3,0);Place(row,child.Action,4,0);
                regionRows.Children.Add(row);
            }
        }
        Open(view.Remedy,"",()=>RunRouteActionAsync(view.Model,view.Model.Routes[0]));
        var issue=Pair(view.Issue,view.Remedy);body.Children.Add(issue);
        var more=new StackPanel{Spacing=7};more.Children.Add(view.Detail);
        Open(view.ViewDevice,T("查看设备","View device"),()=>view.Model.Entry is {} entry?RunOperation(()=>FocusReceiverAsync(entry)):Task.CompletedTask);
        var setup=Action(T("接收端设置","Receiver settings"),()=>view.Model.Entry is {} entry
            ? OpenReceiverSettingsAsync(entry,view.Model.Panel is {Current:{Width:>=2,Height:>=2}} validPanel?validPanel:null,view.Details) : Task.CompletedTask);
        more.Children.Add(Buttons(view.ViewDevice,setup));
        body.Children.Add(more);
        return view;
    }

    readonly Dictionary<string,DisplayRowView> rowControls=new(StringComparer.Ordinal);
    void UpdateGroup(GroupView view,DisplayGroup group)
    {
        view.Model=group;
        var primary=group.Rows[0];var entry=group.Entry;
        var name=entry is null?primary.Address:DisplayName(entry);
        var title=group.Panel?.Connector;
        if(group.Split && group.Routes.Length==2)title=group.Routes[0].Display?.X==group.Routes[1].Display?.X?T("上下双区","Stacked"):T("左右双区","Side by side");
        else if(group.Split)title=T($"{group.Routes.Length} 个区",$"{group.Routes.Length} regions");
        else if(title=="primary")title=T("整屏","Full display");
        if(group.Split && group.Receiver?.Displays.Length>1)title=group.Panel?.Connector+" · "+title;
        view.Name.Text=string.IsNullOrEmpty(title)?name:$"{name}  ·  {title}";
        ToolTip.SetTip(view.Name,view.Name.Text);
        view.Meta.Text=$"{(entry is null?primary.Platform:PlatformName(entry.Platform))} · {primary.Address}";ToolTip.SetTip(view.Meta,view.Meta.Text);
        view.Size.Text=group.Panel is {Active:true} panel?Metric(panel.Current):primary.OutputText.Replace('\n',' ');
        var eligible=group.Rows.Where(row=>row.Checkable).ToArray();
        var checkedCount=eligible.Count(row=>row.Checked);
        view.Box.IsChecked=eligible.Length==0?primary.Checked:checkedCount==0?false:checkedCount==eligible.Length?true:null;
        AutomationProperties.SetName(view.Box,T($"勾选 {view.Name.Text}",$"Select {view.Name.Text}"));
        view.Frame.BorderBrush=group.Selected>0?Brush.Parse("#356263"):OutlineBrush;
        view.Frame.Background=group.Selected>0?Brush.Parse("#112D3C"):Brush.Parse("#0E1D30");
        var failed=group.Routes.Count(item=>item.Output?.Retryable==true);
        var occupied=group.Routes.Count(item=>item.Output?.Occupied==true);
        var unverified=group.Routes.Count(item=>item.Output is {Local:true,Occupied:false,State:"rendering_unverified"});
        var starting=group.Routes.Count(item=>item.Output is {Local:true,Occupied:false,State:"starting" or "video_pairing"});
        var (text,color)=RouteState(group,group.Routes[0]);
        if(group.Split && group.Receiver is {Online:true,Sleeping:false} && primary.Action!="repair")
        {
            text=failed>0?T($"{failed} 路需处理",$"{failed} failed"):
                occupied==group.Routes.Length?T("其他电脑使用中","In use by another PC"):
                group.Live>0?T($"已连接 {group.Live}/{group.Routes.Length} 区",$"{group.Live}/{group.Routes.Length} connected"):
                unverified>0?T("待确认画面","Picture pending"):
                starting>0?T("正在连接","Connecting"):
                occupied>0?T($"他机占用 {occupied}/{group.Routes.Length} 区",$"{occupied}/{group.Routes.Length} in use by another PC"):
                T($"未连接 · {group.Routes.Length} 区",$"Idle · {group.Routes.Length} regions");
            color=failed>0||occupied>0||unverified>0?WarningBrush:group.Live>0?AccentBrush:starting>0?BlueBrush:MutedBrush;
        }
        view.Status.Text=text;view.Status.Foreground=color;ToolTip.SetTip(view.Status,text);
        view.Badge.Background=color==AccentBrush?Brush.Parse("#16443F"):color==WarningBrush||color==DangerBrush?Brush.Parse("#42332B"):color==BlueBrush?SelectedBrush:OutlineBrush;
        var opened=detailKey==group.Id;
        view.Details.Content=opened?T("收起","Less"):T("详情","Details");AutomationProperties.SetName(view.Details,$"{view.Details.Content} · {view.Name.Text}");
        ((Control)view.Detail.Parent!).IsVisible=opened;
        view.ViewDevice.IsVisible=receiverFilter!=group.Entry?.Address;
        var issues=new List<string>();
        var details=new List<string>();
        if(opened && group.Panel is {} physical)details.Add(T("原生 ","Native ")+Metric(physical.Native??physical.Preferred??physical.Current)+T("　实际输出 ","   Output ")+Metric(physical.Current));
        for(var i=0;i<group.Routes.Length;i++)
        {
            var route=group.Routes[i];var row=route.Row;var output=route.Output;
            var box=view.Box;
            if(group.Split)
            {
                var child=view.Children[i];
                if(child.Box.IsVisible){box=child.Box;box.IsChecked=row.Checked;AutomationProperties.SetName(box,$"{name} · {route.Label}");}
                child.Name.Text=route.Label;child.Size.Text=Metric(route.Display?.Current,false);ToolTip.SetTip(child.Size,Metric(route.Display?.Current));
                var state=RouteState(group,route);child.Status.Text=state.Text;child.Status.Foreground=state.Brush;ToolTip.SetTip(child.Status,state.Text);
                child.Action.IsVisible=output?.Retryable==true || row.Action is "region-connect" or "region-release";
                child.Action.Content=Retrying(route)?T("重试中","Retrying"):output?.Retryable==true?T("重试","Retry"):row.ActionText;
                AutomationProperties.SetName(child.Action,$"{child.Action.Content} · {name} · {route.Label}");
            }
            if(!rowControls.TryGetValue(row.Key,out var rowView) || !ReferenceEquals(rowView.Box,box))rowControls[row.Key]=rowView=new(box,row);
            rowView.Model=row;displayedRows[row.Key]=rowView;
            if(!Retrying(route) && group.Receiver?.Online==true && output is {Occupied:false,Error:{Length:>0} error})issues.Add($"{route.Label} · {error}");
            if(opened)
            {
                var notConnected=T("未连接","Not connected");
                if (output is null)
                    details.Add($"{route.Label}   ·   {notConnected}");
                else
                    details.Add($"{route.Label}   ·   {T("虚拟屏","Windows")} {(output.WindowsMode is {} mode?Metric(mode):notConnected)}   ·   {T("串流","Stream")} {(output.StreamMode is {} stream?Metric(stream):notConnected)}");
                var codec = string.Join(" · ", new[] { output?.Codec, output?.Decoder }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (codec.Length != 0) details.Add(codec);
                if (group.Receiver?.CaptureFor(route.Display?.Connector) is { } capture &&
                    capture.Summary(chinese, group.Receiver.CaptureMirror ?? dashboard?.Mirror == true) is { Length: > 0 } captureSummary)
                    details.Add((group.Split ? route.Label + " · " : "") + captureSummary);
                if(output?.State=="rendering_unverified")details.Add(T("已开始解码，接收端尚未确认首帧。","Decoding started. The first frame is unconfirmed."));
            }
        }
        if(opened && !group.Split)
        {
            if(group.Panel==null)details.AddRange(primary.Details.Split('\n'));
            else if(!string.IsNullOrEmpty(primary.ScalingHint))details.Add(primary.ScalingHint);
        }
        if(opened && group.Split && group.Routes.All(item=>item.Display?.RegionId==null))details.Add(T("本机分屏按整屏勾选。发布共享分区后可单独选区。","Private regions are selected together. Publish shared regions for individual selection."));
        view.Detail.Text=string.Join('\n',details.Distinct());
        if(issues.Count==0 && primary.Attention && occupied==0 && !group.Routes.Any(Retrying) && primary.Status!=text)issues.Add(primary.Status);
        view.Issue.Text=string.Join('\n',issues.Distinct());
        view.Remedy.IsVisible=!group.Split&&failed>0||primary.Action is "repair" or "refresh";
        view.Remedy.Content=!group.Split&&failed>0?T("仅重试此屏","Retry display"):primary.ActionText;
        ((Control)view.Issue.Parent!).IsVisible=issues.Count>0||view.Remedy.IsVisible;
    }

    async Task RunRouteActionAsync(DisplayGroup group,DisplayRoute route)
    {
        if(operation!=null || group.Receiver is not {} receiver)return;
        if(route.Row.Action=="repair")await ShowAddReceiverAsync(receiver.Address);
        else if(route.Output?.Retryable==true)await RetryAsync([RetryCommand(receiver,route)]);
        else if(route.Row.Action=="refresh")await RunOperation(()=>SendDashboardAsync("refresh",receiver.Address,receiver.Fingerprint));
        else if(route.Display?.RegionId!=null)await ChangeRegionAsync(route.Row);
    }
}
