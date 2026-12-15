using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    Control toolsWorkspace=null!, deviceNameField=null!, deviceActions=null!;
    readonly Button wakeShortcut=new(), touchShortcut=new(),refreshDevice=new();
    readonly TextBlock toolsTitle=Label(22,TextBrush,true),toolsMeta=Small(""),toolsState=Label(12);
    readonly TextBlock toolsMessage=new(){Foreground=BlueBrush,TextWrapping=TextWrapping.Wrap};
    readonly StackPanel toolsBody=new(){Spacing=11};
    readonly ScrollViewer toolsScroll=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    readonly ContentControl toolsReview=new(){IsVisible=false};
    string? toolsDevice;
    bool managingReceiver=>toolsDevice!=null;
    ListState? beforeTools;
    ToolSnapshot? renderedTools;
    bool pairingExpanded;
    sealed record ToolSnapshot(string Id, long Generation, bool Online, bool Sleeping, bool Requested, string? Issue,
        ReceiverTools Features, string? TouchOwner, bool Mirror, int RetryCount);
    sealed record ToolRoute(string Label, string State, IBrush Color, string Mode);
    ToolRoute[] renderedRoutes=[];
    readonly List<TextBlock> liveStats = [];
    readonly List<TextBlock> liveCaptures = [];
    sealed record ToolReview(string Action,string Identity,string Address,long Generation,bool Online,string Routes);
    ToolReview? pendingTool;

    Grid ReceiverHeader(Control heading, Control tabs)
    {
        var grid=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),RowDefinitions=new RowDefinitions("Auto,Auto"),ColumnSpacing=10};
        tabs.HorizontalAlignment=HorizontalAlignment.Right;
        Place(grid,heading,0,0);Place(grid,tabs,1,0);
        grid.SizeChanged+=(_,e)=>{
            var stacked=e.NewSize.Width<(chinese?510:596);
            Grid.SetColumnSpan(heading,stacked?2:1);
            Grid.SetColumn(tabs,stacked?0:1);Grid.SetColumnSpan(tabs,stacked?2:1);Grid.SetRow(tabs,stacked?1:0);
            grid.RowSpacing=stacked?5:0;
        };
        return grid;
    }

    Control BuildReceiverTools()
    {
        var page=new Grid{Margin=new Thickness(18,12,18,14),RowDefinitions=new RowDefinitions("Auto,*,Auto"),RowSpacing=9};
        var heading=new StackPanel{Spacing=3,Children={Line(toolsTitle,toolsState),toolsMeta}};
        heading.SizeChanged+=(_,e)=>toolsTitle.MaxWidth=Math.Max(90,e.NewSize.Width-114);
        Place(page,ReceiverHeader(heading,ReceiverTabs(ReceiverTab.Tools)),0,0);
        toolsScroll.Content=new StackPanel{Spacing=9,Children={toolsReview,toolsBody}};
        Place(page,toolsScroll,0,1);Place(page,toolsMessage,0,2);
        toolsMessage.PropertyChanged+=(_,e)=>{if(e.Property==TextBlock.TextProperty)toolsMessage.IsVisible=!string.IsNullOrEmpty(toolsMessage.Text);};
        toolsMessage.IsVisible=false;
        KeyDown+=(_,e)=>{if(managingReceiver && e.Key==Key.Escape && toolsReview.IsVisible){CancelToolReview();e.Handled=true;}};
        return page;
    }

    Task OpenReceiverToolsAsync(ReceiverEntry entry,string? intent=null)
    {
        if(operation!=null || closing || trialDecision!=null || pendingChange!=null || !entry.Paired ||
            !devices.Any(d=>d.Id==entry.Id && d.Address==entry.Address) || !inventory.ContainsKey(entry.Id))return Task.CompletedTask;
        LeaveReceiverEditor();
        if(receiverFilter!=entry.Address || workspace.Content!=dashboardPage)ShowLocalScope(entry);
        if(!managingReceiver)beforeTools=CaptureListState();
        selected=entry;toolsDevice=entry.Id;pairingExpanded=intent is "remove" or "pair";
        renderedTools=null;toolsMessage.Text=null;CancelToolReview();
        displayPage.IsVisible=false;toolsWorkspace.IsVisible=true;
        resizeReceiverNavigation?.Invoke();RenderDashboard();toolsScroll.Offset=default;
        return intent!=null?ReviewTool(intent):Task.CompletedTask;
    }

    void LeaveReceiverTools()
    {
        if(!managingReceiver)return;
        toolsDevice=null;renderedTools=null;renderedRoutes=[];CancelToolReview();
        toolsWorkspace.IsVisible=false;displayPage.IsVisible=true;
        toolsBody.Children.Clear();liveStats.Clear();liveCaptures.Clear();resizeReceiverNavigation?.Invoke();
    }

    async Task ReturnFromToolsAsync()
    {
        if(operation!=null || selected is not {} entry)return;
        LeaveReceiverTools();
        if(beforeTools is {} prior)RestoreListState(prior);else RenderDashboard();
        beforeTools=null;
        if(windowsSession!=null)await RunOperation(()=>SendDashboardAsync("focus",entry.Address,entry.Fingerprint));
    }

    static bool TouchTarget(DesktopReceiver d,DesktopOutput o)=>o.Local && !o.Occupied && string.IsNullOrEmpty(o.Error) && ReceiverTouchPolicy.Ready(d.Platform,o.State);
    static string[] TouchTargets(DesktopReceiver d)=>d.Outputs.Where(o=>TouchTarget(d,o)).Select(o=>o.Connector).Order(StringComparer.Ordinal).ToArray();
    bool CanTouch(DesktopReceiver d)
    {
        if(d.Tools?.TouchActive==true)return true;
        if(!d.Online || !d.Requested || d.Sleeping || dashboard?.Mirror==true || d.Tools is not {TouchSupported:true,TouchBlocked:false,Updating:false,Standby:false})return false;
        return ReceiverTouchPolicy.Mapped(d.Platform,d.Displays,TouchTargets(d));
    }
    static bool CanWake(DesktopReceiver d)=>d is { Online:true,Sleeping:false,Tools:{WakeSupported:true,Standby:true,Updating:false} };
    static bool InUseForMaintenance(DesktopReceiver d)=>d.Requested || d.Tools?.Busy==true || d.Outputs.Any(InUse);
    static bool VideoRepairAllowed(DesktopReceiver d)=>d is {Online:true,Sleeping:false,Tools:{PerOutput:false,Updating:false,Standby:false}} && !InUseForMaintenance(d);
    DesktopCommand[] DeviceRetries(DesktopReceiver d)=>retries.Where(r=>r.Address==d.Address && r.Fingerprint==d.Fingerprint).ToArray();
    string TouchLabel(DesktopReceiver d)=>d.Tools?.TouchActive==true?T("关闭触控","Stop touch"):T("允许触控","Allow touch");
    Task RequestTouchAsync()
    {
        if(selected is not {} entry || !inventory.TryGetValue(entry.Id,out var d) || !CanTouch(d))return Task.CompletedTask;
        if(d.Tools?.TouchActive==true)return RunToolAsync("settings-touch",false);
        return managingReceiver ? ReviewTool("touch") : OpenReceiverToolsAsync(entry,"touch");
    }

    string Telemetry(OutputStats s)
    {
        static string Ms(double? value) => value is {} ms && double.IsFinite(ms) && ms >= 0
            ? FormattableString.Invariant($"{ms:0.0} ms") : "—";
        var fps = FormattableString.Invariant($"{s.ReceivedFps:0.0} / {s.DecodedFps:0.0} / {s.RenderedFps:0.0} FPS");
        var drops = s.NetworkDropped is {} network ? T($"网络丢帧 {network} · ", $"Network drops {network} · ") : "";
        drops += T($"本地丢帧 {s.PacerDropped}", $"Local drops {s.PacerDropped}");
        if (s.IdrRequests is {} idr) drops += $" · IDR {idr}";
        return T($"接收 / 解码 / 渲染   {fps}\n解码 {Ms(s.AvgDecodeMs)} · 渲染 {Ms(s.AvgRenderMs)}",
            $"Received / decoded / rendered   {fps}\nDecode {Ms(s.AvgDecodeMs)} · Render {Ms(s.AvgRenderMs)}") + "\n" + drops;
    }

    void RenderReceiverTools(ReceiverEntry? entry,DesktopReceiver? device)
    {
        wakeShortcut.IsVisible=entry!=null && device!=null && CanWake(device);
        touchShortcut.IsVisible=entry!=null && device!=null && CanTouch(device);
        if(touchShortcut.IsVisible)touchShortcut.Content=TouchLabel(device!);
        if(!managingReceiver || entry==null || entry.Id!=toolsDevice || device==null)return;
        var d=device;var info=d.Tools??new ReceiverTools();
        var touchOwner=devices.FirstOrDefault(e=>inventory.GetValueOrDefault(e.Id)?.Tools?.TouchActive==true);
        var ownerName=touchOwner==null?null:DisplayName(touchOwner);
        var snapshot=new ToolSnapshot(entry.Id,d.Generation,d.Online,d.Sleeping,d.Requested,d.Issue,info,ownerName,dashboard?.Mirror==true,DeviceRetries(d).Length);
        var routes=new List<ToolRoute>();
        var samples=new List<(string Details, HostCaptureDiagnostics? Capture)>();
        if(d.Online && !info.Standby && !d.Sleeping)foreach(var group in groups.Where(g=>g.Entry?.Id==entry.Id))
        {
            foreach(var route in group.Routes)
            {
                var output=route.Output;
                var (state,color)=RouteState(group,route);
                var label=group.Split && group.Panel!=null ? $"{PortName(group.Panel)} · {route.Label}" : route.Label;
                string? details=null;
                if(output is {Local:true,Occupied:false})
                {
                    if(output.Error is {Length:>0} error)details=error;
                    else if(output.StreamMode is {} stream)
                    {
                        var video=FormattableString.Invariant($"{Metric(stream,false)} · {stream.Rate:0.##} FPS");
                        var connect = FormattableString.Invariant($"{output.ConnectMs} ms");
                        details=string.Join("  ·  ",new[]{T("串流 ","Stream ")+video,
                            output.BitrateKbps>0 ? FormattableString.Invariant($"{output.BitrateKbps/1000.0:0.##} Mbps") : null,
                            output.Codec, output.Decoder, output.ConnectMs>0 ? T("连接 ","Connected in ") + connect : null
                        }.Where(s=>!string.IsNullOrWhiteSpace(s)));
                    }
                }
                var mode=Metric(route.Display?.Current);
                if(output is {Local:true,Occupied:false,WindowsMode:{} win})mode+=T("   ·   虚拟屏 ","   ·   Windows ")+Metric(win);
                routes.Add(new(label,state,color,mode));
                if (output is {Local:true, Occupied:false, Error:null or "", State:"streaming" or "rendering_unverified", Stats:{} stats})
                    details = string.IsNullOrEmpty(details) ? Telemetry(stats) : details + "\n" + Telemetry(stats);
                samples.Add((details ?? "", d.CaptureFor(route.Display?.Connector)));
            }
        }
        toolsTitle.Text=DisplayName(entry);ToolTip.SetTip(toolsTitle,toolsTitle.Text);
        toolsMeta.Text=$"{PlatformName(entry.Platform)} · {entry.Address}"+(string.IsNullOrWhiteSpace(d.Model)?"":" · "+d.Model);
        toolsState.Text=!d.Online?T("离线","Offline"):info.Updating?T("正在升级","Updating"):d.Sleeping||info.Standby?T("待机中","Standby"):
            ConfirmedCount(d)>0?T("本机已连接","Connected"):T("在线","Online");
        toolsState.Foreground=d.Online&&!d.Sleeping&&!info.Standby?AccentBrush:WarningBrush;
        // Polls normally contain identical values. Do not rebuild focused controls on every tick.
        if(pendingTool is {} pending && !ReviewValid(pending,entry,d))
        {
            CancelToolReview();toolsMessage.Text=T("状态已变化，请重新确认。","Status changed. Review the action again.");
        }
        // Samples follow route order but never participate in the structural comparison.
        void UpdateSamples()
        {
            var count = Math.Min(liveStats.Count, samples.Count);
            for (var i=0; i<count; i++)
            {
                var (details, capture) = samples[i];
                if (liveStats[i].Text != details) liveStats[i].Text=details;
                liveStats[i].IsVisible=details.Length!=0;
                var summary = capture?.Summary(chinese, d.CaptureMirror ?? snapshot.Mirror);
                var host = liveCaptures[i];
                if (host.Text != summary) host.Text = summary;
                host.Foreground = capture?.SoftwareFallback == true ? WarningBrush : MutedBrush;
                host.IsVisible = !string.IsNullOrWhiteSpace(summary);
            }
        }
        if(renderedTools==snapshot && liveStats.Count == samples.Count && routes.SequenceEqual(renderedRoutes))
        {
            UpdateSamples();
            return;
        }
        liveStats.Clear();
        liveCaptures.Clear();
        renderedTools=snapshot;renderedRoutes=routes.ToArray();
        toolsBody.Children.Clear();
        var rows=new List<Control>();
        if(!d.Online)
        {
            rows.Add(ToolRow(info.RepairRequired?T("需要重新配对","Pairing required"):T("无法读取实时状态","Live status unavailable"),
                d.Issue??T("请检查接收端电源和网络。","Check the receiver’s power and network."),
                info.RepairRequired?ToolButton(T("重新配对","Re-pair"),()=>ReviewTool("pair")):ToolButton(T("重新检测","Retry"),()=>RunOperation(RefreshDashboardAsync))));
        }
        else
        {
            if(routes.Count!=0)
            {
                var list=new StackPanel{Spacing=8};
                foreach(var r in routes)
                {
                    if(list.Children.Count!=0)list.Children.Add(Divider());
                    var status=Small(r.State);status.Foreground=r.Color;
                    var label=Label(14,TextBrush,true);label.Text=r.Label;
                    var routeLine=new StackPanel{Spacing=3,Children={Pair(label,status),Hint(r.Mode)}};
                    var sample=Hint("");
                    liveStats.Add(sample);
                    routeLine.Children.Add(sample);
                    var host = Hint("");
                    liveCaptures.Add(host);
                    routeLine.Children.Add(host);
                    list.Children.Add(routeLine);
                }
                UpdateSamples();
                rows.Add(new Border{Background=BackgroundBrush,Padding=new Thickness(13,10),CornerRadius=new CornerRadius(9),Child=list});
            }
            else if(!info.Standby&&!d.Sleeping)rows.Add(Hint(d.Issue??T("暂无可用显示器。","No displays available.")));
            if(d.Sleeping)rows.Add(Hint(T("正在跟随 Windows 待机，请先唤醒主机。","Wake Windows first. This receiver follows the host display.")));
            else if(CanWake(d))rows.Add(ToolRow(T("显示器已待机","Display in standby"),T("唤醒不改变连接方案。","Waking keeps your connection plan."),ToolButton(T("唤醒屏幕","Wake display"),()=>RunToolAsync("settings-wake"),true)));
        }
        if((info.TouchSupported && d.Online) || info.TouchActive)
        {
            var canTouch=CanTouch(d);
            var hint=info.TouchActive?T("仅本次连接，限本机使用的扩展屏。","Only this session’s extended displays on this PC."):
                info.TouchBlocked?T($"触控由「{ownerName??"其他设备"}」使用，请先在该设备关闭。",$"Stop touch on {ownerName??"the other receiver"} first."):
                info.TouchError??(canTouch?T("仅允许操作本机已连接的扩展屏。","Only the extended displays connected to this PC."):
                d.Displays.Length!=1?T("触控需要一块可用的实体屏。","Touch requires a single active physical display."):
                d.Platform!="android" && d.Outputs.Any(o=>o.Local && o.Connector.Contains('~'))?T("此设备仅支持整屏触控。","This receiver supports touch on a full display only."):
                T("请先连接支持触控的扩展屏并等待视频就绪。","Connect a supported extended display and wait for video."));
            var touch=ToolButton(TouchLabel(d),RequestTouchAsync,canTouch && !info.TouchActive);touch.IsEnabled=canTouch;
            rows.Add(ToolRow(T("触控回传","Touch control"),hint,touch));
        }
        toolsBody.Children.Add(ToolCard(T("本机连接","This connection"),"stream",rows));
        var version=info.Version??T("版本未知","Unknown version");
        if(!d.Online)version+=T(" · 上次记录"," · Last known");
        else if(info.Updating)version+=T(" · 正在升级"," · Updating");
        else if(info.UpdateAvailable)version+=T(" · 有可用更新"," · Update available");
        var maintenance=new List<Control>{ToolRow(T("接收端版本","Receiver version"),version,ToolButton(T("查看更新","View updates"),()=>ShowSettingsAsync(entry.Fingerprint)))};
        if(d.Online && info.PerOutput)
        {
            var retry=DeviceRetries(d);
            if(retry.Length>0)
            {
                var action=ToolButton(T("重试失败画面","Retry failed streams"),()=>RetryAsync(DeviceRetries(d)));
                action.IsEnabled=!info.Updating && !d.Sleeping;
                maintenance.Add(ToolRow(T("视频通道","Video channel"),T("仅重试此设备的失败画面。","Only failed streams on this receiver will be retried."),action));
            }
            else maintenance.Add(ToolRow(T("视频通道","Video channel"),T("逐屏连接时自动配对。","Each display pairs automatically when connecting."),ToolButton(T("查看显示器","Displays"),ReturnFromToolsAsync)));
        }
        else if(d.Online)
        {
            var repair=ToolButton(T("修复视频配对","Re-pair video"),()=>ReviewTool("video"));repair.IsEnabled=VideoRepairAllowed(d);
            maintenance.Add(ToolRow(T("视频通道","Video channel"),repair.IsEnabled?T("仅在视频授权异常时使用。","Use only for video authorization errors."):T("请等待设备空闲后再修复。","Wait until the receiver is idle."),repair));
        }
        toolsBody.Children.Add(ToolCard(T("连接维护","Maintenance"),"settings",maintenance));
        if(d.Online && info.CompatibilityModes)
        {
            var toggle=new CheckBox{Content="75 Hz",IsChecked=info.Experimental,IsEnabled=!info.Updating};
            toggle.IsCheckedChanged+=async (_,_)=>{
                if(operation==null && toolsDevice==entry.Id && windowsSession!=null && entry.Address==receiverFilter)
                    await RunToolAsync("settings-experimental",toggle.IsChecked==true);
                else if(toolsDevice==entry.Id){renderedTools=null;RenderDashboard();}
            };
            toolsBody.Children.Add(Card(ToolRow(T("本机连接偏好","Local preferences"),T("仅本机兼容模式，下次连接时允许 75 Hz。","Allow 75 Hz in compatibility mode on the next connection from this PC."),toggle)));
        }
        var expand=ToolButton(pairingExpanded?T("收起","Collapse"):T("展开","Expand"),()=>{
            pairingExpanded=!pairingExpanded;renderedTools=null;RenderDashboard();return Task.CompletedTask;});
        var manage=new List<Control>{ToolRow(T("配对与移除","Pairing and removal"),T("管理这台电脑与接收端的配对。","Manage this PC’s pairing with the receiver."),expand)};
        if(pairingExpanded)
        {
            var pair=ToolButton(T("重新配对","Re-pair"),()=>ReviewTool("pair"));
            pair.IsEnabled=(d.Online||info.RepairRequired) && !info.Updating && !d.Requested;
            var remove=ToolButton(d.Online?T("移除接收端","Remove receiver"):T("移除本机记录","Remove locally"),()=>ReviewTool("remove"));
            remove.Foreground=DangerBrush;remove.BorderBrush=Brush.Parse("#683945");remove.IsEnabled=!info.Updating;
            manage.Add(ToolRow(T("设备配对","Device pairing"),pair.IsEnabled?T("使用接收端显示的六位码重新配对。","Use the receiver’s six-digit code."):PairBlockedReason(d),pair));
            manage.Add(ToolRow(T("移除设备","Remove device"),d.Online?T("会尝试解除本机配对并清理本机独占分区。","Requests unpairing and cleanup of this PC’s private regions."):T("设备离线，无法确认远端授权已清除。","The receiver is offline. Remote access cannot be verified."),remove));
        }
        toolsBody.Children.Add(Card(ToolRows(manage)));
    }

    static StackPanel ToolRows(IEnumerable<Control> rows)
    {
        var panel=new StackPanel{Spacing=11};
        foreach(var row in rows){if(panel.Children.Count>0)panel.Children.Add(Divider());panel.Children.Add(row);}
        return panel;
    }
    static Border ToolCard(string title,string symbol,List<Control> rows)=>Card(new StackPanel{Spacing=12,Children={Line(Symbol(symbol),Section(title)),ToolRows(rows)}});
    Control ToolRow(string title,string hint,Control action)
    {
        var label=Label(14,TextBrush,true);label.Text=title;
        var help=Hint(hint);help.FontSize=13;
        action.VerticalAlignment=VerticalAlignment.Center;
        return Pair(new StackPanel{Spacing=3,Children={label,help}},action,14);
    }
    Button ToolButton(string text,Func<Task> action,bool primary=false)
    {
        var b=Action(text,action);b.MinWidth=chinese?102:132;b.MinHeight=36;b.HorizontalContentAlignment=HorizontalAlignment.Center;
        if(primary)Primary(b);return b;
    }

    string PairBlockedReason(DesktopReceiver d)=>d.Tools?.Updating==true?T("正在升级，请稍后重试。","Wait for the update to finish."):
        d.Requested?T("请先断开本机与此设备的连接。","Disconnect this PC from the receiver first."):T("设备离线，请先恢复网络连接。","Reconnect the receiver to the network first.");

    ToolReview ReviewKey(string kind,ReceiverEntry entry,DesktopReceiver d)
    {
        var affected=kind=="touch" ? TouchTargets(d) : d.Outputs.Where(o=>o.Local && !o.Occupied && InUse(o)).Select(o=>o.Connector).Order(StringComparer.Ordinal).ToArray();
        return new(kind,entry.Id,entry.Address,d.Generation,d.Online,string.Join('\n',affected));
    }

    bool ReviewValid(ToolReview review,ReceiverEntry entry,DesktopReceiver d)=>
        review==ReviewKey(review.Action,entry,d) && d.Tools?.Updating!=true && review.Action switch
        {
            "touch"=>CanTouch(d) && d.Tools?.TouchActive!=true,
            "video"=>VideoRepairAllowed(d),
            "remove"=>true,
            _=>false
        };

    void CancelToolReview(){pendingTool=null;toolsReview.IsVisible=false;toolsReview.Content=null;toolsBody.IsEnabled=true;}
    Task ReviewTool(string kind)
    {
        if(!managingReceiver || selected is not {} entry || EditorReceiver is not {} d || operation!=null)return Task.CompletedTask;
        if(kind=="pair")
        {
            if(!d.Requested && d.Tools?.Updating!=true && (d.Online||d.Tools?.RepairRequired==true))return ShowAddReceiverAsync(entry.Address);
            toolsMessage.Text=PairBlockedReason(d);return Task.CompletedTask;
        }
        var review=ReviewKey(kind,entry,d);
        if(!ReviewValid(review,entry,d)){toolsMessage.Text=T("当前状态下无法执行此操作。","This action is currently unavailable.");return Task.CompletedTask;}
        pendingTool=review;toolsBody.IsEnabled=false;toolsMessage.Text=null;
        var targets=TouchTargets(d);var live=d.Outputs.Count(o=>o.Local && !o.Occupied && InUse(o));
        var labels=groups.Where(g=>g.Entry?.Id==entry.Id).SelectMany(g=>g.Routes.Where(r=>r.Output is {} o && TouchTarget(d,o))
            .Select(r=>g.Split && g.Panel!=null?$"{PortName(g.Panel)} · {r.Label}":r.Label)).ToArray();
        var scope=string.Join(T("、",", "),labels.Length==targets.Length?labels:targets);
        var prompt=kind switch{
            "touch"=>T($"允许此设备在本次连接中触控「{scope}」？",$"Allow touch on {scope} for this session?"),
            "video"=>T("重新建立视频通道授权？设备六位码配对保持不变。","Renew video authorization? Device pairing will be kept."),
            _ when d.Online=>T($"断开本机 {live} 路画面，清理本机方案和草稿，并尝试解除配对及清理本机独占分区。其他电脑保持配对。",$"Disconnect {live} local streams, clear local plans and drafts, and request unpairing and removal of this PC’s private regions. Other PCs stay paired."),
            _=>T("仅清理本机连接、方案和草稿。接收端未确认解除配对。","Clear connections, plans and drafts on this PC only. Remote unpairing is unconfirmed.")};
        var cancel=Action(T("取消","Cancel"),()=>{CancelToolReview();return Task.CompletedTask;});
        var confirm=ToolButton(kind=="remove"?T("确认移除","Remove"):T("确认","Confirm"),async()=>{
            if(!ReferenceEquals(pendingTool,review) || toolsDevice!=entry.Id || operation!=null)return;
            CancelToolReview();
            if(EditorReceiver is not {} current || !ReviewValid(review,entry,current))
            {toolsMessage.Text=T("状态已变化，请重新确认。","Status changed. Review the action again.");return;}
            if(kind=="touch")await RunToolAsync("settings-touch",true,targets);
            else if(kind=="video")await RunToolAsync("settings-pair-video");
            else await RemoveFromToolsAsync(entry,current);
        },kind!="remove");
        if(kind=="remove"){confirm.Foreground=DangerBrush;confirm.BorderBrush=DangerBrush;}
        var content=new StackPanel{Spacing=7,Children={Section($"{DisplayName(entry)} · {entry.Address}"),Hint(prompt),Line(cancel,confirm)}};
        toolsReview.Content=Card(content);toolsReview.IsVisible=true;toolsScroll.Offset=default;
        Dispatcher.UIThread.Post(()=>{if(toolsReview.Content!=null)cancel.Focus();},DispatcherPriority.Loaded);
        return Task.CompletedTask;
    }

    Task RunToolAsync(string action,bool? value=null,string[]? targets=null)
    {
        if(windowsSession is not {} session || selected is not {} entry || entry.Address!=receiverFilter || EditorReceiver is not {} d)return Task.CompletedTask;
        var command=new DesktopCommand(action,entry.Address,entry.Fingerprint,entry.DeviceId,Value:value,Generation:d.Generation,RowKeys:targets);
        return RunOperation(async()=>{
            CancelToolReview();toolsMessage.Text=SettingsProgressText(action);
            try
            {
                var reply=await session.SendAsync(command);
                ApplyDashboardReply(reply);
                if(toolsDevice==entry.Id)toolsMessage.Text=reply.Settings?.Message;
            }
            finally { if(toolsDevice==entry.Id){renderedTools=null;RenderDashboard();} }
        });
    }

    Task RemoveFromToolsAsync(ReceiverEntry entry,DesktopReceiver d)=>RunOperation(async()=>{
        if(windowsSession is not {} session || toolsDevice!=entry.Id)return;
        var paths=d.Displays.Concat(receiverEdits.TryGetValue(entry.Id,out var edit)?edit.Screens.Values.Select(x=>x.Screen):[])
            .Select(ScreenDraftPath).Distinct().ToArray();
        var reply=await session.SendAsync(new DesktopCommand("remove",entry.Address,entry.Fingerprint,entry.DeviceId,Value:!d.Online));
        ApplyDashboardReply(reply);
        if(devices.Any(x=>x.Id==entry.Id))throw new InvalidOperationException(T("设备未移除，请核对连接状态后重试。","Receiver still present. Check the connection and try again."));
        receiverEdits.Remove(entry.Id);
        foreach(var key in activeDrafts.Keys.Where(k=>k.Receiver==entry.Id).ToArray())activeDrafts.Remove(key);
        drafts.Remove(entry.Id);
        if(UseDiskDrafts)foreach(var path in paths)ScheduleDraft(path,null);
        await ShowAllDisplaysAsync();
        dashboardStatus.Text=reply.Dashboard?.Message;
    });
}
