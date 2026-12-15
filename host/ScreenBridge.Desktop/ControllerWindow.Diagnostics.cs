using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    SplitUiMeasurements? measurements;

    void PrepareMeasurement()
    {
        var probe = new SplitUiMeasurements(Program.Started);
        measurements = probe;
        canvas.FrameDrawn += probe.Drawn;
    }

    void StartDiagnostics()
    {
        if(DashboardLab){_ = RunDashboardSmokeAsync();return;}
        var option = Array.FindIndex(arguments, arg => arg is "--smoke" or "--measure");
        if (option < 0 || option + 1 >= arguments.Length) return;
        var report = arguments[option + 1];
        if (arguments[option] == "--smoke")
        {
            if (arguments.Contains("--narrow")) { Width = 760; Height = 570; }
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try { Smoke(report); }
                catch (Exception error)
                {
                    File.WriteAllText(report, error.ToString());
                    Environment.ExitCode = 1;
                }
                Close();
            };
            timer.Start();
            return;
        }
        if (measurements is not { } probe) return;
        var index = -30; // Allow both frameworks to settle before recording.
        var schedule = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(17) };
        schedule.Tick += (_, _) =>
        {
            if (index == SplitUiMeasurements.Samples)
            {
                schedule.Stop();
                File.WriteAllText(report, probe.Report("Avalonia"));
                Close();
                return;
            }
            if (index >= 0)
            {
                if (index == 0) probe.CaptureIdle();
                var weights = SplitUiMeasurements.SampleRatio(index);
                probe.MeasureUpdate(() => ApplyRatio(true, weights, true));
            }
            index++;
        };
        schedule.Start();
    }

    void CheckDiscoveryRows(DesktopReceiver saved)
    {
        var known = new ReceiverDiscovery.Candidate(System.Net.IPAddress.Parse(saved.Address), saved.DeviceId!, saved.Fingerprint, saved.Platform, true);
        var moved = known with { Address = System.Net.IPAddress.Parse("192.0.2.22"), Fingerprint = known.Fingerprint.ToUpperInvariant() };
        foreach (var candidate in new[] { known, moved, known with { CanPair = false } })
        {
            var row = DiscoveryResultRow(candidate, _ => throw new InvalidOperationException("Saved receiver was selectable"));
            if (row.Children.OfType<Button>().Any() || row.Children.Last() is not TextBlock { Focusable: false } status ||
                status.Text != T("已匹配", "Paired"))
                throw new InvalidOperationException("Saved receiver must have a static paired label");
        }
        foreach (var candidate in new[] { known with { Fingerprint = "new-key" }, known with { DeviceId = "new-device" } })
        {
            ReceiverDiscovery.Candidate? selected = null;
            var row = DiscoveryResultRow(candidate, item => selected = item);
            var button = row.Children.OfType<Button>().Single();
            if (!button.IsEnabled || !Equals(button.Content, T("匹配", "Match")))
                throw new InvalidOperationException("A new identity at a saved IP must be matchable");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (selected != candidate) throw new InvalidOperationException("Match did not select the new receiver");
        }
    }

    async Task CheckPairingDialogAsync(DesktopReceiver saved)
    {
        var scans = 0;
        var known = new ReceiverDiscovery.Candidate(System.Net.IPAddress.Parse(saved.Address), saved.DeviceId!, saved.Fingerprint, saved.Platform, true);
        var other = new ReceiverDiscovery.Candidate(System.Net.IPAddress.Parse("192.0.2.19"), "other", "other-key", "windows", true);
        var closed = ShowReceiverDialogAsync(null, (_, progress) =>
        {
            scans++;
            progress.Report(known);
            return Task.FromResult(new[] { known, other, known });
        });
        var dialog = OwnedWindows.Single();
        IEnumerable<T> Visible<T>() where T : Control => dialog.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        Button FindButton(string text) => Visible<Button>().Single(b => Equals(b.Content, text));
        async Task Click(string text)
        {
            FindButton(text).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        void Capture(string suffix)
        {
            var index = Array.IndexOf(arguments, "--snapshot");
            if (index < 0 || index + 1 >= arguments.Length) return;
            var path = arguments[index + 1];
            using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(dialog.ClientSize, dialog.RenderScaling),
                new Avalonia.Vector(96 * dialog.RenderScaling, 96 * dialog.RenderScaling));
            image.Render(dialog);
            image.Save(Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + suffix + ".png"));
        }
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (scans != 0) throw new InvalidOperationException("Opening the receiver dialog triggered discovery");
            await Click(T("扫描局域网", "Scan local network"));
            await Click(T("重新扫描", "Scan again"));
            if (scans != 2 || Visible<TextBlock>().Count(t => t.Text == T("已匹配", "Paired")) != 1)
                throw new InvalidOperationException("Repeat scan lost or duplicated the paired label");
            Capture("-scan");
            await Click(T("匹配", "Match"));
            var boxes = Visible<TextBox>().ToArray();
            if (boxes.Length != 6 || boxes.Any(b => b.PasswordChar != '\0') || pairingCode.PasswordChar != '\0')
                throw new InvalidOperationException("Pairing digits should be visible");
            const string sample = "072416";
            boxes[0].Text = sample;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (string.Concat(boxes.Select(b => b.Text)) != sample || !FindButton(T("完成配对", "Complete pairing")).IsEnabled)
                throw new InvalidOperationException("Six-digit paste did not preserve leading zero or enable explicit confirmation");
            Capture("-pairing");
            await Click(T("返回", "Back"));
            if (boxes.Any(b => !string.IsNullOrEmpty(b.Text)) || scans != 2)
                throw new InvalidOperationException("Back must clear the code and retain scan results");
        }
        finally { dialog.Close(); await closed; }
    }

    async Task CheckConnectAuthorizationAsync(DesktopReceiver receiver, DesktopDashboard model, DisplaySplitPlan split)
    {
        var edited = model with { Dirty = true, MainActionDisconnect = false };
        ApplyDashboardReply(new DesktopReply(Dashboard: edited));
        var entry = selected;
        var filter = receiverFilter;
        var command = new DesktopCommand("connect",receiver.Address,receiver.Fingerprint,receiver.DeviceId,
            Connector:receiver.Displays[0].Connector,Plan:split,Generation:receiver.Generation,Epoch:receiver.Config?.Epoch);
        var prompt = DesktopElevationPrompt.Create("modes",2,[new(960,1080,60),new(1280,1440,45)],chinese);
        var priorDrafts = drafts.ToArray();
        var focus = narrow ? compactAction : connectPlan;
        var originalStatus = (dashboardStatus.Text,connectionStatus.Text);
        foreach (var outcome in new[] { "cancel", "escape", "confirm", "repeat" })
        {
            dashboardStatus.Text = "Previous selection";
            connectionStatus.Text = "Previous connection";
            if (!focus.Focus(NavigationMethod.Tab)) throw new InvalidOperationException("Connect button is not focusable");
            var sent = new List<DesktopCommand>();
            DesktopReply? result = null;
            Task<DesktopReply> Send(DesktopCommand request)
            {
                if (operation == null || !connectingPlan) throw new Exception("Connect escaped RunOperation");
                sent.Add(request);
                return Task.FromResult(new DesktopReply(ElevationPrompt: sent.Count == 1 || outcome == "repeat" ? prompt : null));
            }
            var pending = RunConnectionAsync(async () => result = await SendConnectAsync(command, Send));
            var dialog = OwnedWindows.Single();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var visible = dialog.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible).ToArray();
                var confirm = visible.OfType<Button>().Single(b => Equals(b.Content, prompt.ConfirmText));
                var cancel = visible.OfType<Button>().Single(b => Equals(b.Content, T("取消","Cancel")));
                var body = visible.OfType<TextBlock>().Single(b => b.Text == prompt.Message);
                var title = visible.OfType<TextBlock>().Single(b => b.Text == prompt.Title);
                if (!cancel.IsFocused || dialog.Title != prompt.Title || body.TextWrapping != Avalonia.Media.TextWrapping.Wrap ||
                    body.TextLayout.TextLines.Count < 5 || !body.Text!.Contains("960 × 1080 @ 60 Hz") ||
                    visible.OfType<ScrollViewer>().Any(scroll => scroll.Extent.Height > scroll.Viewport.Height + 1) ||
                    sent.Count != 1 || sent[0] != command || pending.IsCompleted)
                    throw new InvalidOperationException("Unexpected authorization content, clipping or early replay");
                foreach (Control control in new Control[] { title, body, cancel, confirm })
                {
                    var origin = control.TranslatePoint(default, dialog) ?? throw new InvalidOperationException("Detached prompt control");
                    if (origin.X < 0 || origin.Y < 0 || control.Bounds.Height < 16 || control.Bounds.Width < 30 ||
                        origin.X + control.Bounds.Width > dialog.ClientSize.Width + 1 || origin.Y + control.Bounds.Height > dialog.ClientSize.Height + 1 ||
                        control is TextBlock text && (text.TextLayout.Height > text.Bounds.Height + 1 || text.TextLayout.Width > text.Bounds.Width + 1))
                        throw new InvalidOperationException($"Clipped authorization control {control.Bounds} in {dialog.ClientSize}");
                }
                if (outcome == "cancel" && Array.IndexOf(arguments,"--snapshot") is var index && index >= 0 && index+1 < arguments.Length)
                {
                    var path = arguments[index+1];
                    using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(dialog.ClientSize,dialog.RenderScaling),
                        new Vector(96*dialog.RenderScaling,96*dialog.RenderScaling));
                    image.Render(dialog);
                    image.Save(Path.Combine(Path.GetDirectoryName(path)??"",Path.GetFileNameWithoutExtension(path)+"-authorization.png"));
                }
                if (outcome == "escape") dialog.RaiseEvent(new KeyEventArgs { RoutedEvent=InputElement.KeyDownEvent, Key=Key.Escape });
                else (outcome == "cancel" ? cancel : confirm).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await pending.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally { foreach (var owned in OwnedWindows.ToArray()) owned.Close(); }
            if (outcome is "cancel" or "escape")
            {
                if (result != null || sent.Count != 1 || !focus.IsFocused || selected != entry || receiverFilter != filter ||
                    dashboardStatus.Text != "Previous selection" || connectionStatus.Text != "Previous connection" ||
                    dashboard != edited || !drafts.SequenceEqual(priorDrafts) || !displayedRows[model.Rows[0].Key].Box.IsChecked.GetValueOrDefault())
                    throw new InvalidOperationException("Cancelling authorization lost focus, selection or draft");
            }
            else if (sent.Count != 2 || sent[1] != command with { ConfirmElevation = true } || (outcome == "confirm") != (result != null) ||
                (outcome == "confirm" && dashboardStatus.Text != edited.Message) ||
                (outcome == "repeat" && dashboardStatus.Text != T("虚拟屏配置已变化，请重新点击连接。","Virtual display requirements changed. Select Connect again.")))
                throw new InvalidOperationException("Connect must retry the unchanged command once and reject repeated prompts");
        }
        ApplyDashboardReply(new DesktopReply(Dashboard:model));
        (dashboardStatus.Text,connectionStatus.Text) = originalStatus;
    }

    async Task RunDashboardSmokeAsync()
    {
        var report=arguments[Array.IndexOf(arguments,"--dashboard-smoke")+1];
        try
        {
            const string testAddress="192.0.2.18", testIdentity="dashboard-identity";
            var remoteMode=new Mode(1080,1920,60);
            var physical=new DisplayInfo("primary",64,114,remoteMode,[remoteMode],Active:true,Primary:true);
            var split=DisplaySplitPlan.Create(physical,1,2);
            var regions=split.Calculate(remoteMode).Select(region=>new DisplayInfo($"primary~{region.Id}",64,57,new Mode(region.Width,region.Height,60),[new Mode(region.Width,region.Height,60)],
                Active:true,X:region.X,Y:region.Y,Number:region.Id,Parent:physical.Connector,RegionId:region.Id.ToString())).ToArray();
            var layout=new PublishedLayout(split,regions.ToDictionary(region=>region.Number,region=>region.RegionId!),1);
            var config=new ReceiverConfig("test",1,T("会议室副屏","Meeting room"),[layout],[],"test-1",CanRotate:true,CanShare:true);
            var receiver=new DesktopReceiver(testAddress,testIdentity,"mock","android",true,true,[physical],
                [new DesktopOutput("primary~1","streaming",null,false,Codec:"H.264",Decoder:"MediaCodec"),new DesktopOutput("primary~4","in_use",null,true)],
                null,Online:true,Config:config,Generation:1,Published:regions,SavedCount:1);
            var rows=regions.Select((region,index)=>new DesktopDisplayRow(region.Connector,testAddress,testIdentity,config.Name,region,index==0?T("上区","Top"):T("下区","Bottom"),"1080 × 960\n60 Hz","1080 × 960",
                index==0?T("已连接","Connected"):T("其他电脑使用中","In use by another PC"),index==0?"#76EAD4":"#ffce89",index==0?T("释放","Release"):T("详情","Details"),index==0?"region-release":"details",index==0,index==0,index==0,index==0,false)).ToArray();
            var model=new DesktopDashboard(rows,false,true,false,true,null,false,"Disconnect all",true,true,false,[],0,T("上区 · 已连接","Top · Connected"),"",false,T("已选 1 路","1 selected"));
            StartDashboardUpdates(new DesktopReply([receiver],Dashboard:model));
            if (!statusTimer.IsEnabled || dashboard != model || operation is not null)
                throw new InvalidOperationException("Initial dashboard must start polling without a blocking network refresh.");
            statusTimer.Stop();
            CheckDiscoveryRows(receiver);
            if (OperatingSystem.IsWindows()) await CheckPairingDialogAsync(receiver);
            var entry=devices.Single();
            await FocusReceiverAsync(entry);
            if(connectPlan.Content?.ToString()!=T("排列屏幕","Arrange displays")||!disconnectReceiver.IsVisible||!receiverOptions.IsVisible||displayedRows.Count!=2||displayedRows["primary~4"].Box.IsEnabled)
                throw new InvalidOperationException("The shared region controls were inconsistent");
            var firstGroup=groups.Single();detailKey=firstGroup.Id;RenderDashboard();
            if(!groupsShown[firstGroup.Id].Detail.IsEffectivelyVisible || groupsShown[firstGroup.Id].Children.Count!=2 ||
               !displayedRows[rows[0].Key].Box.IsEnabled || groups.Single().Live!=1 || groups.Single().Selected!=1)
                throw new InvalidOperationException("Shared details, confirmed streams or available region controls were inconsistent");
            if(groupsShown[firstGroup.Id].Detail.Text?.Contains("H.264 · MediaCodec")!=true)
                throw new InvalidOperationException("Codec and decoder should share a line in display details");
            detailKey=null;RenderDashboard();
            if(arguments.Contains("--narrow")){Width=760;Height=570;}
            var capture=Array.IndexOf(arguments,"--snapshot");
            async Task Snapshot(string suffix)
            {
                await Task.Delay(190);
                foreach (var selector in this.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible))
                {
                    if (selector.Bounds.Height < 32 || selector.CornerRadius.TopLeft != 8 || selector.Background?.ToString() != "#ff192e47")
                        throw new InvalidOperationException($"Unexpected selector metrics or color: {selector.Bounds}, {selector.Background}");
                }
                if(capture<0||capture+1>=arguments.Length)return;
                using var image=new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(ClientSize,RenderScaling),new Avalonia.Vector(96*RenderScaling,96*RenderScaling));
                image.Render(this);var path=arguments[capture+1];image.Save(Path.Combine(Path.GetDirectoryName(path)??"",Path.GetFileNameWithoutExtension(path)+suffix+".png"));
            }
            await Snapshot("-device");
            await CheckConnectAuthorizationAsync(receiver,model,split);
            await VerifyConnectionToolsAsync(receiver,model,Snapshot);
            if(narrow!=arguments.Contains("--narrow"))throw new InvalidOperationException("Unexpected responsive layout");
            await VerifyDisplayLayoutAsync(Snapshot);
            var freeRow=rows[1] with{Checkable=true,Available=true,Status="Ready",Action="region-connect"};
            var freeReceiver=receiver with{Outputs=[receiver.Outputs[0]]};
            ApplyDashboardReply(new DesktopReply([freeReceiver],Dashboard:model with{Rows=[rows[0],freeRow]}));
            if(groupsShown[firstGroup.Id].Box.IsChecked!=null || !displayedRows[freeRow.Key].Box.IsEnabled)
                throw new InvalidOperationException("Partially selected shared monitor must have a mixed checkbox");
            ApplyDashboardReply(new DesktopReply([freeReceiver with{Online=false}],Dashboard:model with{Rows=[rows[0] with{Available=false},freeRow with{Available=false}]}));
            if(displayedRows[freeRow.Key].Box.IsEnabled||!displayedRows[rows[0].Key].Box.IsEnabled)throw new InvalidOperationException("Offline rows may only be unchecked");
            var tempRows=new[]{rows[0] with{SessionOverride="released",Running=false,Action="region-connect"},freeRow with{SessionOverride="temporary",Running=true,Action="region-release"}};
            ApplyDashboardReply(new DesktopReply([freeReceiver with{Outputs=[new DesktopOutput(regions[1].Connector,"streaming",null,false)]}],Dashboard:model with{Rows=tempRows,MainActionDisconnect=false}));
            if(mainAction!=PrimaryAction.Arrange||planChanges.IsVisible||groupsShown[firstGroup.Id].Children[1].Status.Text!=T("临时连接","Temporary"))
                throw new InvalidOperationException("Temporary use must not prompt a plan reversal");
            var waiting=receiver with {Outputs=[receiver.Outputs[0] with{State="rendering_unverified"},receiver.Outputs[1]]};
            ApplyDashboardReply(new DesktopReply([waiting],Dashboard:model));
            if(groups.Single().Live!=0||liveNumber.Text!="0"||retries.Length!=0)throw new InvalidOperationException("Unconfirmed decoding counted as playback");
            var legacyCapture = new HostCaptureDiagnostics("libx264", "Radeon (TM) 535", true, "RAM");
            var single = receiver with { Displays=[], Outputs=[], Published=null, CaptureMirror=true,
                LegacyOutput=new DesktopOutput("primary", "streaming", null, false, HostCapture:legacyCapture) };
            var singleRow = rows[0] with { Display=null, DisplayLabel="primary", Details="1920 × 1080" };
            ApplyDashboardReply(new DesktopReply([single], Dashboard:model with { Rows=[singleRow] }));
            detailKey = groups.Single().Id;
            RenderDashboard();
            var primarySummary = legacyCapture.Summary(chinese, true);
            if (groupsShown[detailKey].Detail.Text?.Split('\n').Count(line => line == primarySummary) != 1)
                throw new InvalidOperationException("Missing legacy mirror diagnostics without a route display");
            ApplyDashboardReply(new DesktopReply([single], Dashboard:model with { Rows=[singleRow with { Details=singleRow.Details+"\n"+primarySummary }] }));
            if (groupsShown[detailKey].Detail.Text?.Split('\n').Count(line => line == primarySummary) != 1)
                throw new InvalidOperationException("Legacy host diagnostics were duplicated in display details");
            detailKey = null;
            var legacyRegions=regions.Select(item=>item with {RegionId=null}).ToArray();
            var legacy=receiver with {Config=config with {Name=T("小米 6","Mi 6"),Layouts=[]},Published=null,SplitDisplays=legacyRegions,SavedSplit=split,SavedCount=2,
                Outputs=legacyRegions.Select(item=>new DesktopOutput(item.Connector,"streaming",null,false,WindowsMode:item.Current,StreamMode:item.Current)).ToArray()};
            DesktopReceiver Whole(string address,string platform,string name,Mode mode,string connector)
            {
                var panel=physical with{Connector=connector,Current=mode,Modes=[mode]};
                return new DesktopReceiver(address,"test-"+address,"test-"+address,platform,true,true,[panel],
                    [new DesktopOutput(connector,"streaming",null,false,WindowsMode:mode,StreamMode:mode)],null,Online:true,Config:config with{Layouts=[],Name=name},Generation:2,SavedCount:1);
            }
            var pc=Whole("192.0.2.19","linux",T("办公桌副屏","Office display"),new Mode(1920,1080,60),"DP-1");
            var phone=Whole("192.0.2.20","android",T("红米手机","Redmi"),new Mode(1080,2160,60),"primary");
            var devicesForTest=new[]{legacy,pc,phone};
            var wholeRows=devicesForTest.Select(item=>rows[0] with{Key=item.Address+"|"+item.Displays[0].Connector,Address=item.Address,Fingerprint=item.Fingerprint,
                Display=item.Displays[0],DisplayLabel=item.Displays[0].Connector,Action="details",Details=Metric(item.Displays[0].Current)}).ToArray();
            var healthy=model with {Rows=wholeRows,RetainCount=4};
            await ShowAllDisplaysAsync();ApplyDashboardReply(new DesktopReply(devicesForTest,Dashboard:healthy));
            if(groups.Length!=3 || groups.Sum(item=>item.Live)!=4 || displayedRows.Count!=3 || groups[0].Selected!=2 ||
                groupsShown[groups[0].Id].Children.Any(item=>item.Box.IsVisible) || mainAction!=PrimaryAction.Arrange)
                throw new InvalidOperationException("Legacy split must have two routes with one physical checkbox");
            await Snapshot("");
            var failing=legacy with {Outputs=[legacy.Outputs[0],legacy.Outputs[1] with {State="error",Error=T("未收到首帧","First frame missing"),Retryable=true}]};
            ApplyDashboardReply(new DesktopReply([failing,pc,phone],Dashboard:healthy with{MainActionDisconnect=false,RetainCount=3}));
            if(retries.Length!=1 || retries[0].Connector!=legacyRegions[1].Connector || retries[0].Action!="retry-output" || mainAction!=PrimaryAction.Retry || groups[0].Live!=1)
                throw new InvalidOperationException("Retry targeted a healthy output or an entire receiver");
            await Snapshot("-retry");
            var originalRetry=retries.Single();
            ApplyDashboardReply(new DesktopReply([failing with{Generation=2},pc,phone],Dashboard:healthy with{MainActionDisconnect=false,RetainCount=3}));
            if(LatestRetry(originalRetry)?.Generation!=2 || LatestRetry(originalRetry with{RowKey="different"})!=null || LatestRetry(originalRetry with{Edid="other"})!=null)
                throw new InvalidOperationException("Retry did not revalidate the route against the latest generation");
            pendingRetry=retries.Single();connectingPlan=true;RenderDashboard();
            if(groupsShown[groups[0].Id].Children[1].Status.Text!=T("正在重试…","Retrying…") || connectPlan.Content?.ToString()!=T("取消连接","Cancel connection"))
                throw new InvalidOperationException("Retry progress or cancellation is missing");
            pendingRetry=null;connectingPlan=false;
            ApplyDashboardReply(new DesktopReply([failing,pc,phone],Dashboard:healthy with{MainActionDisconnect=false,RetainCount=2,RemovedOutputs=[phone.Config!.Name]}));
            if(!retryOnly.IsVisible||mainAction!=PrimaryAction.Apply||!planHint.Text!.Contains(phone.Config.Name)||!compactSummary.Text!.Contains(T("需处理","failed")))
                throw new InvalidOperationException("A retry masked a pending disconnect or saved plan action");
            displayFilter=DisplayFilter.Attention;RenderDashboard();
            if(groupsShown.Count!=1||!selectionNote.IsVisible||displayedRows.Count!=1)throw new InvalidOperationException("Filtering changed plan scope");
            displayFilter=DisplayFilter.All;
            ApplyDashboardReply(new DesktopReply(devicesForTest,Dashboard:healthy with{Dirty=true,Rows=[wholeRows[0],wholeRows[1],wholeRows[2] with{Checked=false}],RemovedOutputs=[phone.Config!.Name],RetainCount=3}));
            if(!savePlan.IsVisible||!undoSelection.IsVisible||mainAction!=PrimaryAction.Apply||!planHint.Text!.Contains(phone.Config!.Name))throw new InvalidOperationException("Draft impact not shown");
            if(narrow){planExpanded=true;UpdateCompactPanel();}
            await Snapshot("-draft");
            if(narrow){planExpanded=false;UpdateCompactPanel();}
            ApplyDashboardReply(new DesktopReply([],Dashboard:healthy with{Rows=[],Active=false,MainActionDisconnect=false}));
            if(groupsShown.Count!=0||!emptyPanel.IsEffectivelyVisible||connectPlan.IsVisible)throw new InvalidOperationException("First-use view unavailable");
            await Snapshot("-first");
            ApplyDashboardReply(new DesktopReply([receiver],Dashboard:model));await FocusReceiverAsync(devices.Single());
            UpdateLayout();
            await Task.Delay(50);
            if(!narrow && (listScroll.Bounds.Width<250 || planScroll.Bounds.X<listScroll.Bounds.Right-1))
                throw new InvalidOperationException($"Display list overlapped by plan panel (list={listScroll.Bounds}, plan={planScroll.Bounds})");
            const string intel = "Intel(R) UHD Graphics 620", radeon = "Radeon (TM) 535";
            var gpuSummary = $"DISPLAY43 → {intel} · {T("驱动偏好", "Driver preference")} {intel}";
            desktopSettings=new DesktopSettings(chinese?"zh-CN":"en",false,true,true,"ScreenBridge",testAddress,testIdentity,false,"balanced",false,120,true,false,true,"","",true,false,"0.4.3-desktop.7","",false,null,false,null,[],null,GpuSummary:gpuSummary,
                GpuOptions:[new(intel, false, true, true, "integrated"), new(radeon, true, false, true, "discrete")],
                CurrentGpuPreference:intel, RecommendedGpu:intel, CanChangeGpu:true);
            workspace.Content=BuildSettingsPage(()=>{});
            foreach(var index in new[]{0,3,1,2})
            {
                await ChooseSettingsTab(index);
                if(settingsPage?.Content is not Avalonia.Controls.StackPanel {Children.Count:>0}||settingsTabs.Count(tab=>Equals(tab.Background,SelectedBrush))!=1 || !Equals(settingsTabs[index].Background,SelectedBrush))
                    throw new InvalidOperationException("Settings navigation lost selected section");
                if(index==3)
                {
                    var label = T("在接收端画面显示性能叠加信息", "Show performance overlay on receiver");
                    var checkbox = settingsPage.GetLogicalDescendants().OfType<CheckBox>()
                        .FirstOrDefault(box => box.Content is TextBlock text && text.Text == label);
                    if(checkbox is not { IsChecked:false, Content:TextBlock { TextWrapping:Avalonia.Media.TextWrapping.Wrap } overlay, Parent:StackPanel { Spacing:4 } })
                        throw new InvalidOperationException("Missing default-off, wrapping overlay preference");
                    if(narrow) checkbox.MaxWidth = 160;
                    UpdateLayout();
                    if(overlay.Bounds.Width <= 0 || overlay.Bounds.Width > checkbox.Bounds.Width || checkbox.Bounds.Height < overlay.Bounds.Height ||
                        overlay.TextLayout.Height > overlay.Bounds.Height + 1 || narrow && overlay.TextLayout.TextLines.Count < 2)
                        throw new InvalidOperationException("Overlay preference text is clipped");
                    if(narrow) checkbox.ClearValue(MaxWidthProperty);
                }
                if(index==1 && settingsPage.GetLogicalDescendants().OfType<ComboBox>().Any())
                    throw new InvalidOperationException("PC diagnostics must not ask for a receiver");
                if(index==1)
                {
                    var populated = desktopSettings;
                    desktopSettings = populated with { GpuSummary = "" };
                    RenderSettings();
                    UpdateLayout();
                    if (!settingsPage.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                        t.Text == T("主机显卡与虚拟屏归属 · 未读取", "Host GPU & virtual display adapter · Unavailable")))
                        throw new InvalidOperationException("Empty GPU summary did not show the unavailable label");
                    desktopSettings = populated;
                    RenderSettings();
                    UpdateLayout();
                    var gpu = settingsPage.GetLogicalDescendants().OfType<TextBlock>().SingleOrDefault(t => t.Text?.Contains(gpuSummary) == true);
                    if (gpu is not { IsEffectivelyVisible:true, Focusable:false, TextWrapping:Avalonia.Media.TextWrapping.Wrap } ||
                        gpu.Bounds.Width <= 0 || settingsScroll == null || gpu.Bounds.Width > settingsScroll.Bounds.Width ||
                        gpu.TextLayout.Width > gpu.Bounds.Width + 1 || gpu.TextLayout.Height > gpu.Bounds.Height + 1)
                        throw new InvalidOperationException("Missing or clipped read-only GPU and virtual display summary");
                    void VerifyGpuControls(bool enabled)
                    {
                        UpdateLayout();
                        var buttons = settingsPage.GetLogicalDescendants().OfType<Button>().Where(b => b.Tag is string tag && tag.StartsWith("gpu-", StringComparison.Ordinal)).ToArray();
                        string[] expected = [T("自动（优先有硬编的独显） → ", "Auto (prefer discrete HW encoder) → ") + intel,
                            T($"切换核显 ({intel})", $"Use integrated ({intel})"), T($"切换独显 ({radeon})", $"Use discrete ({radeon})"), T("恢复驱动默认", "Driver default")];
                        if (!buttons.Select(b => b.Tag).SequenceEqual(["gpu-auto", "gpu-integrated", "gpu-discrete", "gpu-default"]) ||
                            buttons.Where((b,i) => b.IsEffectivelyEnabled != enabled || !b.IsEffectivelyVisible || b.Bounds.Width > settingsScroll.Bounds.Width ||
                                b.Content is not TextBlock label || label.Text != expected[i] || label.Bounds.Width <= 0 || label.TextLayout.Width > label.Bounds.Width + 1 ||
                                label.TextLayout.Height > label.Bounds.Height + 1 || label.Bounds.Height > b.Bounds.Height).Any())
                            throw new InvalidOperationException("Wrong, clipped or unavailable render GPU actions");
                        var labels = settingsPage.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                        if (!labels.Contains(intel + T(" · 核显 · 硬编可用", " · Integrated · HW encode")) ||
                            !labels.Contains(radeon + T(" · 独显 · 无硬编", " · Discrete · No HW encode")) ||
                            labels.Contains(T("请先断开全部串流后再切换虚拟屏渲染显卡。", "Disconnect all streams before changing the virtual display render GPU.")) == enabled ||
                            settingsPage.GetLogicalDescendants().OfType<ComboBox>().Any())
                            throw new InvalidOperationException("GPU capabilities, idle warning or PC-local scope incorrect");
                    }
                    VerifyGpuControls(true);
                    if (OperatingSystem.IsWindows())
                    {
                        var select = settingsPage.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag,"gpu-integrated"));
                        select.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                        var confirm = OwnedWindows.Single();
                        if (confirm.Title != T("应用渲染显卡", "Apply render GPU") ||
                            !confirm.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(intel) == true &&
                                t.Text.Contains("UAC") && t.Text.Contains(T("重新连接", "reconnect"))))
                            throw new InvalidOperationException("Render GPU confirmation omitted target, UAC or virtual display reconnection");
                        confirm.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, T("取消", "Cancel")))
                            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        if (OwnedWindows.Count != 0 || operation != null) throw new InvalidOperationException("Cancelling GPU maintenance started a command");
                    }
                    ApplyDashboardReply(new DesktopReply(Dashboard:model with { CanChangeGpu=false }));
                    VerifyGpuControls(false);
                    await Snapshot("-gpu-busy");
                    ApplyDashboardReply(new DesktopReply(Dashboard:model with { CanChangeGpu=true, Active=false }));
                    VerifyGpuControls(true);
                }
                await Snapshot("-settings-"+index);
            }
            await VerifyUpdateButtonsAsync(Snapshot);
            workspace.Content=dashboardPage;
            await VerifyReceiverWorkspaceAsync(Snapshot);
            ApplyDashboardReply(new DesktopReply([receiver],Dashboard:model));await FocusReceiverAsync(devices.Single());
            UpdateLayout();
            await Task.Delay(50);
            if(!narrow && (listScroll.Bounds.Width<250 || planScroll.Bounds.X<listScroll.Bounds.Right-1))
                throw new InvalidOperationException($"Display list overlapped by plan panel (list={listScroll.Bounds}, plan={planScroll.Bounds})");
            var other=physical with {Connector="DP-2",Current=new Mode(2560,1440,60),EdidSha256="other"};
            var localDraft=DisplaySplitPlan.Create(physical,1,3);
            ApplyDashboardReply(new DesktopReply([receiver with {Displays=[physical,other],SavedPlans=[localDraft]}],Dashboard:model));
            await OpenReceiverSettingsAsync(devices.Single(),other);
            if(activeDisplay?.Connector!="DP-2" || mode.Width!=2560)throw new InvalidOperationException("Receiver settings opened the wrong physical display");
            if(loadSplitDraft.IsVisible)throw new InvalidOperationException("Draft for a different display was offered");
            preset.SelectedIndex=SplitLayoutPresets.Sizes.Length;
            columnRatio.Text="1:2:1";rowRatio.Text="1:1";
            if(visibleRows.Count!=6 || columnPixels.Text!="640 / 1280 / 640 px" || rowPixels.Text!="720 / 720 px")
                throw new InvalidOperationException("Live custom layout did not follow the selected physical display");
            await Task.Delay(180);
            var splitCapture=Array.IndexOf(arguments,"--split-snapshot");
            if(splitCapture>=0 && splitCapture+1<arguments.Length)
            {
                using var image=new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(ClientSize,RenderScaling),new Avalonia.Vector(96*RenderScaling,96*RenderScaling));
                image.Render(this);image.Save(arguments[splitCapture+1]);
            }
            columnCount.SelectedIndex=3;
            if(plan?.Slots.Length!=8 || validForPlayback || !save.IsEnabled || !layoutStatus.Text!.Contains("3 × 3"))
                throw new InvalidOperationException("Older receivers must allow a larger draft without applying it");
            SwitchScreen(physical);
            if(plan?.Slots.Length!=2||!scopeSelector.IsVisible||!validForPlayback)throw new InvalidOperationException("Published regions failed to load");
            if(!loadSplitDraft.IsVisible)throw new InvalidOperationException("Missing local draft on a published screen");
            LoadLocalSplitDraft();
            if(visibleRows.Count!=3||receiver.Config?.Layouts?[0].Plan.Slots.Length!=2)throw new InvalidOperationException("Local draft modified the published layout");
            ApplyDashboardReply(new DesktopReply([receiver with {Config=config with {Revision=2,Name="Remote edit"}}],Dashboard:model));
            if(string.IsNullOrEmpty(sharedNotice.Text)||applySplitPlan.IsEnabled)throw new InvalidOperationException("Stale editor did not block publishing");
            File.WriteAllText(report,"PASS: dashboard, connect authorization layout, cancel and single retry, pairing, retry isolation, filters, update button sizing and spacing, receiver tools, host encoder and fallback, GPU summary and PC-only render GPU actions (idle, busy, idle), scoped touch, draft preservation, display layout canvas and dropdown keyboard controls, receiver editor, region access radios and help, approval, rotation, same-EDID displays, draft isolation, occupancy, offline and unplug, 3x2 grid, legacy limit, stale revision and shared regions.");
        }
        catch(Exception error){File.WriteAllText(report,error.ToString());Environment.ExitCode=1;}
        finally {Close();}
    }

    async Task VerifyConnectionToolsAsync(DesktopReceiver original, DesktopDashboard model, Func<string,Task> snapshot)
    {
        if(Title?.Contains("  v")!=true)throw new InvalidOperationException("Missing controller version in title");
        var tools=new ReceiverTools(Version:"0.5.4",PerOutput:true,TouchSupported:true);
        var video=new Mode(1080,960,60);
        var d=original with{Tools=tools,Outputs=[original.Outputs[0] with{StreamMode=video,WindowsMode=video,Codec="H.264",Decoder="MediaCodec",ConnectMs=321,BitrateKbps=12000},original.Outputs[1]]};
        void Apply(DesktopReceiver item)=>ApplyDashboardReply(new DesktopReply([item],Dashboard:model));
        Apply(d);
        if(!touchShortcut.IsVisible || wakeShortcut.IsVisible)throw new InvalidOperationException("Incorrect shortcut availability");
        await snapshot("-tools-shortcut");
        await OpenReceiverToolsAsync(devices.Single());
        if(!managingReceiver || !toolsWorkspace.IsVisible || settingsWorkspace.IsVisible || displayPage.IsVisible || renderedRoutes.Length!=2)
            throw new InvalidOperationException("Unexpected receiver tools navigation");
        await snapshot("-tools");
        var foreign=d with { Address="192.0.2.20", Fingerprint="other-touch", DeviceId="second", Tools=tools with{TouchActive=true},
            Config=d.Config! with{Name="Touch source"} };
        ApplyDashboardReply(new DesktopReply([d with{Tools=tools with{TouchBlocked=true}},foreign],Dashboard:model));
        if(renderedTools?.TouchOwner!="Touch source" || touchShortcut.IsVisible || CanTouch(EditorReceiver!))
            throw new InvalidOperationException("Another receiver's touch session can be stopped here");
        Apply(d);
        var first=toolsBody.Children[0];Apply(d);
        if(first!=toolsBody.Children[0])throw new InvalidOperationException("Unchanged snapshot rebuilt maintenance buttons");
        var button=toolsBody.GetLogicalDescendants().OfType<Button>().First(b=>b.IsEnabled);
        if(liveStats.Count!=2)throw new InvalidOperationException("Expected one telemetry slot per route");
        if(!button.Focus(NavigationMethod.Tab) || !button.IsFocused)
            throw new InvalidOperationException("Could not establish keyboard focus before the telemetry test");
        var block=liveStats[0];
        var host=liveCaptures[0];
        var hardware=new HostCaptureDiagnostics("h264_qsv","Intel(R) UHD Graphics 620",false,"VRAM");
        var fallback=new HostCaptureDiagnostics("libx264","Radeon (TM) 535",true,"RAM");
        void ShowCapture(HostCaptureDiagnostics capture, bool mirror = false, bool? captureMirror = null) => ApplyDashboardReply(new DesktopReply(
            [d with { CaptureMirror=captureMirror, Outputs=[d.Outputs[0] with { HostCapture=capture }, d.Outputs[1] with { HostCapture=hardware }] }],
            Dashboard:model with { Mirror=mirror }));
        ShowCapture(hardware);
        if (host.Text != T("主机编码 QSV (VRAM) · Intel(R) UHD Graphics 620", "Host QSV (VRAM) · Intel(R) UHD Graphics 620") ||
            !host.IsVisible || liveCaptures[1].IsVisible || !button.IsFocused || host != liveCaptures[0] || first != toolsBody.Children[0])
            throw new InvalidOperationException("Hardware encoder lost focus, rebuilt controls or leaked onto an occupied route");
        await snapshot("-tools-hardware");
        ShowCapture(fallback);
        UpdateLayout();
        if (!button.IsFocused || host != liveCaptures[0] || !host.IsEffectivelyVisible || host.Focusable || host.Foreground != WarningBrush ||
            host.Text?.Contains(T("libx264（软件回退）", "libx264 (software fallback)")) != true || !host.Text.Contains("(RAM) · Radeon (TM) 535") ||
            !host.Text.Contains(T("虚拟屏所在显卡未启用硬件编码", "hardware encoding inactive on the virtual display GPU")) ||
            host.Bounds.Width <= 0 || host.Bounds.Width > toolsScroll.Bounds.Width || host.TextLayout.Height > host.Bounds.Height+1 ||
            host.TextWrapping != Avalonia.Media.TextWrapping.Wrap || host.TextLayout.Width > host.Bounds.Width+1)
            throw new InvalidOperationException("Software fallback warning clipped, missing or disruptive");
        await snapshot("-tools-fallback");
        ShowCapture(hardware);
        if (host != liveCaptures[0] || host.Foreground != MutedBrush || !host.IsVisible || !button.IsFocused ||
            host.Text != hardware.Summary(chinese, false))
            throw new InvalidOperationException("Returning to hardware encoding retained the fallback warning or lost focus");
        ShowCapture(fallback, mirror:true);
        var mirrorHost = liveCaptures[0];
        if (!mirrorHost.IsVisible || mirrorHost.Foreground != WarningBrush ||
            mirrorHost.Text?.Contains(T("主屏所在显卡未启用硬件编码", "hardware encoding inactive on the primary display GPU")) != true ||
            mirrorHost.Text.Contains(T("虚拟屏", "virtual display")))
            throw new InvalidOperationException("Mirror fallback must identify the primary display GPU");
        ShowCapture(fallback, mirror:true, captureMirror:false);
        if (liveCaptures[0].Text != fallback.Summary(chinese, false))
            throw new InvalidOperationException("Selected mirror mode overrode an active extended display");
        Apply(d with { Outputs=[d.Outputs[0] with { HostCapture=hardware, Local=false }, d.Outputs[1]] });
        if (liveCaptures.Any(t => t.IsVisible)) throw new InvalidOperationException("Foreign host diagnostics were visible");
        Apply(d);
        // Ownership changes can alter structural route state, unlike encoder samples.
        first=toolsBody.Children[0]; block=liveStats[0];
        button=toolsBody.GetLogicalDescendants().OfType<Button>().First(b=>b.IsEnabled);
        if (!button.Focus(NavigationMethod.Tab)) throw new InvalidOperationException("Could not restore telemetry test focus");
        foreach(var (fps,mbps) in new[]{(57,10),(48,12)})
        {
            Apply(d with { Outputs=[d.Outputs[0] with { Stats=new OutputStats(60,59,fps,null,1,3.2,1.2,2),
                BitrateKbps=mbps*1000 },d.Outputs[1]] });
            if(liveStats.Count!=2 || first!=toolsBody.Children[0] || block!=liveStats[0] || !button.IsFocused || !block.IsVisible ||
                block.Text?.Contains(FormattableString.Invariant($"{fps:0.0} FPS"))!=true || !block.Text.Contains(FormattableString.Invariant($"{mbps} Mbps")) ||
                !block.Text.Contains("H.264") || !block.Text.Contains("MediaCodec") || !block.Text.Contains("321 ms") ||
                !block.Text.Contains(T("解码 3.2 ms", "Decode 3.2 ms")) || !block.Text.Contains(T("渲染 1.2 ms", "Render 1.2 ms")) ||
                !block.Text.Contains("IDR 2") || liveStats[1].IsVisible)
                throw new InvalidOperationException("Live telemetry lost focus, rebuilt controls or exposed another output");
        }
        await snapshot("-tools-live");
        Apply(d);
        if(block.Text?.Contains("IDR")==true || block.Text?.Contains("MediaCodec")!=true || !button.IsFocused)
            throw new InvalidOperationException("Expired telemetry should leave the negotiated profile and focus intact");
        await RequestTouchAsync();
        if(!toolsReview.IsVisible || TouchTargets(d).Length!=1)throw new InvalidOperationException("Wrong touch confirmation scope");
        var review=toolsReview.Content;
        ShowCapture(fallback);
        if (!toolsReview.IsVisible || toolsReview.Content != review || liveCaptures[0].Text?.Contains("libx264") != true)
            throw new InvalidOperationException("Host encoder update disrupted a pending confirmation");
        Apply(d with { Outputs=[d.Outputs[0] with { Stats=new OutputStats(60,59,51,null,1,double.NaN,-1,2) },d.Outputs[1]] });
        if(!toolsReview.IsVisible || toolsReview.Content!=review || block.Text?.Contains("51.0 FPS")!=true ||
            !block.Text.Contains(T("解码 — · 渲染 —", "Decode — · Render —")))
            throw new InvalidOperationException("A telemetry tick disrupted the confirmation or displayed invalid timings");
        Apply(d with{Outputs=[d.Outputs[0] with{StreamMode=video with{Rate=45}},d.Outputs[1]]});
        if(!toolsReview.IsVisible)throw new InvalidOperationException("A rate change cancelled a valid touch confirmation");
        await snapshot("-tools-touch");
        Apply(d with{Tools=tools with{TouchBlocked=true}});
        if(toolsReview.IsVisible || CanTouch(EditorReceiver!) || touchShortcut.IsVisible)throw new InvalidOperationException("Touch ownership leaked to another receiver");
        var sleeping=d with{Platform="linux",Tools=new ReceiverTools(Version:"0.5.3",UpdateAvailable:true,WakeSupported:true,Standby:true,CompatibilityModes:true),Requested=false,Outputs=[]};
        Apply(sleeping);
        await OpenReceiverToolsAsync(devices.Single());
        if(!wakeShortcut.IsVisible || touchShortcut.IsVisible || CanWake(sleeping with{Sleeping=true}))throw new InvalidOperationException("Incorrect standby behavior");
        await snapshot("-tools-standby");
        Apply(sleeping with{Online=false,Issue=T("接收端离线","Receiver offline")});
        await ReviewTool("remove");
        if(!toolsReview.IsVisible || wakeShortcut.IsVisible || VideoRepairAllowed(EditorReceiver!))throw new InvalidOperationException("Offline controls are unsafe");
        await snapshot("-tools-offline");
        Apply(d);
        if(toolsReview.IsVisible)throw new InvalidOperationException("Going online must invalidate local-only removal");
        await ReviewTool("remove");
        Apply(d with{Fingerprint="different-device"});
        if(managingReceiver || toolsReview.IsVisible || receiverFilter!=null)throw new InvalidOperationException("A replacement receiver inherited a confirmation");
        Apply(d);await FocusReceiverAsync(devices.Single());
        var legacy=d with{Config=null,IdleSeconds=120,Tools=new ReceiverTools(LegacyPower:true)};
        Apply(legacy);await OpenReceiverSettingsAsync(devices.Single());standby.SelectedIndex=2;
        if(!baseFields.IsVisible || deviceNameField.IsVisible || !saveDevice.IsEnabled || MakeRequest(ChangeKind.Device,legacy) is not {Action:"settings-idle",Number:300})
            throw new InvalidOperationException("Legacy receiver lost its standby controls");
        standby.SelectedIndex=1;await ReturnFromSettingsAsync();Apply(d);
        await OpenReceiverSettingsAsync(devices.Single(),original.Displays[0]);
        receiverName.Text="draft-name";
        await OpenReceiverToolsAsync(devices.Single());
        await OpenReceiverSettingsAsync(devices.Single());
        if(!editingReceiver || managingReceiver || receiverName.Text!="draft-name" || activeDisplay?.Connector!=original.Displays[0].Connector)
            throw new InvalidOperationException("Switching tabs lost the device draft");
        receiverName.Text=original.Config!.Name;
        await ReturnFromSettingsAsync();
        Apply(original);
    }

    async Task VerifyUpdateButtonsAsync(Func<string,Task> snapshot)
    {
        var initial = desktopSettings!;
        var receiver = new DesktopDeviceUpdate("192.0.2.19", "test-192.0.2.19", "linux", "0.5.3", "0.5.4", null, true, true, false);
        foreach (var pending in new[] { false, true })
        {
            desktopSettings = initial with
            {
                ClientVersion = T("当前版本 v0.5.3", "Current version v0.5.3"),
                ClientStatus = pending ? T("已下载 v0.5.4", "Downloaded v0.5.4") : T("发现新版本 v0.5.4", "Version v0.5.4 is available"),
                ClientUpdateAvailable = true, PendingVersion = pending ? "0.5.4" : null, ApplyOnExit = pending,
                ReleaseNotes = "v0.5.4", Receivers = [receiver with { StagedVersion = pending ? "0.5.4" : null }]
            };
            RenderSettings();
            await snapshot(pending ? "-update-pending" : "-update-available");
            var rows = settingsPage!.GetVisualDescendants().OfType<WrapPanel>().Where(p => p.Children.FirstOrDefault() is Button).ToArray();
            if (rows.Length != 2 || rows[0].Children.Count != (pending ? 4 : 3) || rows[1].Children.Count != 3)
                throw new InvalidOperationException("Unexpected update actions");
            var first = rows[0].Children[0].Bounds;
            var second = rows[0].Children[1].Bounds;
            var tolerance = 1 / RenderScaling + 0.01;
            if (!pending && (Math.Abs(first.Width - second.Width) > tolerance || Math.Abs(first.Height - second.Height) > tolerance))
                throw new InvalidOperationException($"Check and download sizes differ: {first}, {second}");
            foreach (var row in rows)
            {
                Rect? previous = null;
                foreach (var button in row.Children.Cast<Button>())
                {
                    var bounds = button.Bounds;
                    if (bounds.Height < 36 - tolerance || bounds.Right > row.Bounds.Width + tolerance)
                        throw new InvalidOperationException($"Clipped update action: {bounds} in {row.Bounds}");
                    if (previous is { } last)
                    {
                        var gap = bounds.Y == last.Y ? bounds.X - last.Right : bounds.Y - last.Bottom;
                        if (Math.Abs(gap - 8) > tolerance)
                            throw new InvalidOperationException($"Unexpected update button gap: {last}, {bounds}");
                    }
                    previous = bounds;
                }
            }
        }
        updateTarget=receiver.Fingerprint;
        desktopSettings=initial with{Receivers=[receiver with{Address="192.0.2.10",Fingerprint="other"},receiver]};
        RenderSettings();
        await snapshot("-update-target");
        var highlightedCard=settingsPage!.GetVisualDescendants().OfType<Border>().Single(b=>Equals(b.BorderBrush,AccentBrush) && b.Child is StackPanel);
        if(!highlightedCard.GetLogicalDescendants().OfType<TextBlock>().Any(b=>b.Text?.Contains(receiver.Address)==true))
            throw new InvalidOperationException("Update link selected the wrong receiver");
        updateTarget=null;
        desktopSettings = initial;
        RenderSettings();
    }

    async Task VerifyDisplayLayoutAsync(Func<string,Task> snapshot)
    {
        var previous = workspace.Content;
        topologyPage ??= BuildDisplayLayoutPage();
        workspace.Content = topologyPage;
        RenderReceiverNavigation();
        var longName = T("办公室 · 主机与会议室副屏的扩展排列方案", "Office · Extended layout for the workstation and meeting room displays");
        DesktopLayoutTile[] tiles = [new("local", "1", T("主显示器", "Main display"), "", 0, 0, 1920, 1080, true, true),
            new("right", "2", T("会议室 · 右区", "Meeting room · Right region"), "", 1920, 0, 960, 1080, false, false)];
        try
        {
            ShowTopology(new(tiles, [new("office", longName), new("home", T("家庭", "Home"))], "office", true, false, null), true);
            topologyCanvas.SelectTile("right");
            UpdateLayout();
            if (topologyCanvas.Bounds.Height < ClientSize.Height * .54 || topologyCanvas.Bounds.Width < 420 || topologyTilePicker.SelectedIndex != 1 || topologyStatus.IsVisible)
                throw new InvalidOperationException($"Insufficient display layout space or stale selection: canvas {topologyCanvas.Bounds}, window {ClientSize}");
            await snapshot("-layout");
            VerifyLayoutToolbars();
            topologyProfiles.Focus(NavigationMethod.Tab);
            void KeyPress(Key key, KeyModifiers modifiers = KeyModifiers.None) => topologyProfiles.RaiseEvent(
                new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            KeyPress(Key.Down, KeyModifiers.Alt);
            await Task.Delay(90);
            var popup = topologyProfiles.GetVisualDescendants().OfType<Popup>().Single();
            if (!topologyProfiles.IsDropDownOpen || popup.Child is not Border border || border.Background?.ToString() != "#ff112239" ||
                topologyProfiles.ContainerFromIndex(0) is not ComboBoxItem { IsSelected: true } option || option.Bounds.Height < 32)
                throw new InvalidOperationException($"Profile dropdown did not show themed selection: {popup.Child}, {(popup.Child as Border)?.Background}");
            var capture = Array.IndexOf(arguments, "--snapshot");
            if (capture >= 0 && capture + 1 < arguments.Length)
            {
                using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(border.Bounds.Size, RenderScaling), new Avalonia.Vector(96 * RenderScaling, 96 * RenderScaling));
                image.Render(border);
                image.Save(Path.ChangeExtension(arguments[capture + 1], ".dropdown.png"));
            }
            KeyPress(Key.Escape);
            if (topologyProfiles.IsDropDownOpen || topologyProfiles.SelectedIndex != 0) throw new InvalidOperationException("Esc changed the saved profile");
            KeyPress(Key.Down);
            if (topologyProfiles.SelectedIndex != 1) throw new InvalidOperationException("Arrow selection failed");
            KeyPress(Key.Up);
            KeyPress(Key.Enter);
            KeyPress(Key.Enter);
            if (topologyProfiles.IsDropDownOpen || topologyProfiles.SelectedIndex != 0) throw new InvalidOperationException("Enter did not confirm the selected profile");
            topologyCanvas.NudgeSelected(10, 0);
            if (!topologyDirty.IsVisible || !topologyUndo.IsEnabled || !topologyApply.IsEnabled) throw new InvalidOperationException("Nudging lost the draft indicator or actions");
            topologyCanvas.Undo();
            if (topologyDirty.IsVisible) throw new InvalidOperationException("Undo retained the draft indicator");
        }
        finally { topologyProfiles.IsDropDownOpen = false; workspace.Content = previous; RenderReceiverNavigation(); }
    }

    void VerifyLayoutToolbars()
    {
        Rect InWindow(Control c) => new(c.TranslatePoint(default, this) ?? throw new InvalidOperationException("Detached layout control"), c.Bounds.Size);
        var canvasRect = InWindow(topologyCanvas);
        var overlay = topologyZoom.FindAncestorOfType<Border>()!;
        var zoomRect = InWindow(overlay);
        var beside = this.InputHitTest(new Point(zoomRect.X - 5, zoomRect.Center.Y));
        var inside = this.InputHitTest(zoomRect.Center) as Visual;
        if (Math.Abs(canvasRect.Right - zoomRect.Right - 8) > 1 || Math.Abs(canvasRect.Bottom - zoomRect.Bottom - 8) > 1 ||
            !canvasRect.Contains(zoomRect.TopLeft) || beside != topologyCanvas || inside is null || (inside != overlay && !overlay.IsVisualAncestorOf(inside)))
            throw new InvalidOperationException($"Zoom toolbar hit test: beside={beside?.GetType().Name}, inside={inside?.GetType().Name}, overlay={zoomRect}, canvas={canvasRect}");

        foreach (var control in new Control[] { topologyProfiles, topologySave, topologyRename, topologyDelete, topologyRestore, topologySync, topologyReset })
        {
            var rect = InWindow(control);
            if (!control.IsEffectivelyVisible || rect.Width <= 0 || rect.Bottom > canvasRect.Top || rect.Left < canvasRect.Left || rect.Right > canvasRect.Right)
                throw new InvalidOperationException($"Header action clipped: {control} at {rect}");
        }
        var picker = InWindow(topologyTilePicker);
        var footerButtons = topologyPage!.GetVisualDescendants().OfType<Button>().Where(b => InWindow(b).Y > canvasRect.Bottom).ToArray();
        if (picker.Y < canvasRect.Bottom || footerButtons.Length != 7 || footerButtons.Any(b => {
            var rect = InWindow(b);
            return Math.Abs(rect.Center.Y - picker.Center.Y) > 2 || rect.Bottom > ClientSize.Height || rect.Left < picker.Right || rect.Right > canvasRect.Right;
        })) throw new InvalidOperationException("Display picker, four nudges and three actions must fit on one row");

        var zoomButtons = overlay.GetVisualDescendants().OfType<Button>().ToArray();
        void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Click(zoomButtons[1]); if (topologyZoom.Text != "122%") throw new InvalidOperationException("Zoom in failed");
        Click(zoomButtons[0]); if (topologyZoom.Text != "100%") throw new InvalidOperationException("Zoom out did not reverse zoom in");
        Click(zoomButtons[0]); Click(zoomButtons[2]);
        if (topologyZoom.Text != "100%" || topologyCanvas.SelectedTile?.Id != "right" || topologyCanvas.CanUndo)
            throw new InvalidOperationException("Fit changed the layout draft or selection");
    }

    async Task VerifyReceiverWorkspaceAsync(Func<string,Task> snapshot)
    {
        var wide=new Mode(1920,1080,60);var small=new Mode(1366,768,60);
        var first=new DisplayInfo("DP-1",500,280,wide,[wide],Active:true,EdidSha256:"same-panel",SharedEdid:true);
        var second=first with{Connector="DP-2",Current=small,Modes=[small]};
        var config=new ReceiverConfig("workspace",7,T("办公桌副屏","Office display"),[],[],"sync",CanRotate:true,CanShare:true,MaxGridAxis:8);
        var device=new DesktopReceiver("192.0.2.18","mock-device","workspace","linux",false,true,[first,second],
            [new DesktopOutput("DP-2","in_use",null,true)],null,Online:true,Config:config,Generation:3,IdleSeconds:300);
        DesktopDisplayRow Row(DisplayInfo d)=>new(d.Connector,device.Address,device.Fingerprint,"Debian",d,d.Connector,Metric(d.Current),"",T("可用","Available"),"#76ead4",T("详情","Details"),"details",false,true,true,false,false);
        var page=new DesktopDashboard([Row(first),Row(second)],false,false,false,true,null,false,"",false,false,false,[],0,"","",false);
        DesktopReply State(DesktopReceiver r)=>new([r],Dashboard:page);
        ApplyDashboardReply(State(device with{Outputs=[]}));await ShowAllDisplaysAsync();displayFilter=DisplayFilter.Available;RenderDashboard();
        var source=groupsShown.Values.Single(g=>g.Model.Panel?.Connector=="DP-2");detailKey=source.Model.Id;RenderDashboard();
        var originalContent=workspace.Content;
        await OpenReceiverSettingsAsync(devices.Single(),source.Model.Panel,source.Details);
        ApplyDashboardReply(State(device));
        if(scopeSelector.IsEffectivelyVisible)throw new InvalidOperationException("A whole display should not offer region access");
        if(workspace.Content!=originalContent||displayPage.IsVisible||!settingsWorkspace.IsVisible||activeDisplay?.Connector!="DP-2"||OwnedWindows.Count!=0)
            throw new InvalidOperationException("Device details did not open the exact parent inline");
        columnRatio.Text="1:1";
        if(columnPixels.Text!="682 / 684 px" || applySplitPlan.IsEnabled || !save.IsEnabled || !Occupied)throw new InvalidOperationException("Occupied display became writable");
        var capable=config with{LayoutApproval=true,RegionCapacity=4};
        ApplyDashboardReply(State(device with{Config=capable}));
        if(!sharedLayout || !applySplitPlan.IsEnabled || MakeRequest(ChangeKind.Layout,EditorReceiver!)?.Action!="config-request" ||
            !Equals(applySplitPlan.Content,T("请求更改","Request change")))throw new InvalidOperationException("Occupied display must require the current user's approval");
        if(!scopeSelector.IsEffectivelyVisible || sharedScope.IsChecked!=true || privateScope.IsChecked!=false)
            throw new InvalidOperationException("Region access did not show exactly one saved choice");
        new Avalonia.Controls.Automation.Peers.RadioButtonAutomationPeer(privateScope).Select();
        if(sharedLayout || privateScope.IsChecked!=true || sharedScope.IsChecked!=false || pendingChange!=null ||
           MakeRequest(ChangeKind.Layout,EditorReceiver!) is not {Action:"config-request",Value:true})
            throw new InvalidOperationException("Choosing private access must change only the draft and preserve owner approval");
        privateScope.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Right});
        if(!sharedLayout || privateScope.IsChecked!=false || sharedScope.IsChecked!=true || pendingChange!=null)
            throw new InvalidOperationException("Keyboard selection lost mutual exclusion or submitted a draft");
        if(ToolTip.GetTip(scopeHelp) is not TextBlock hover || scopeHelp.Flyout is not Flyout {Content:TextBlock explanation} help ||
            hover.Text!=explanation.Text || hover.MaxWidth>340 || !scopeHelp.Focusable)
            throw new InvalidOperationException("Mouse and keyboard region access help diverged");
        scopeHelp.Focus(NavigationMethod.Pointer);
        await snapshot("-region-access");
        ToolTip.SetIsOpen(scopeHelp,true);
        // ShowAt opens synchronously. A different window can legitimately dismiss the flyout on the next dispatcher turn.
        help.ShowAt(scopeHelp);
        try
        {
            if(!help.IsOpen || ToolTip.GetTip(scopeHelp)!=null || ToolTip.GetIsOpen(scopeHelp))throw new InvalidOperationException("Region access help overlapped its hover tip");
        }
        finally { help.Hide(); }
        if(help.IsOpen || ToolTip.GetTip(scopeHelp)!=hover)throw new InvalidOperationException("Closing region access help did not restore its hover tip");
        var pending=new LayoutChange("review","DP-2","pending",plan,false,false,true,false,1,["DP-2~1","DP-2~2"],["DP-2"],0,60,["DP-2~1","DP-2~2"]);
        ApplyDashboardReply(State(device with{Config=capable with {Changes=[pending]},Outputs=[new("DP-2","streaming",null,false)]}));
        if(privateScope.IsEffectivelyEnabled || sharedScope.IsEffectivelyEnabled || !scopeHelp.IsEffectivelyEnabled)
            throw new InvalidOperationException("Pending approval must lock the choices but keep help available");
        if(!changeBar.IsVisible||applySplitPlan.IsEnabled||!changeBar.GetLogicalDescendants().OfType<Button>().Any(b=>Equals(b.Content,T("同意并重连","Allow & reconnect"))))throw new InvalidOperationException("Missing owner consent");
        var restore=changeBar.GetLogicalDescendants().OfType<CheckBox>().ToArray();
        if(restore.Length!=2)throw new InvalidOperationException("Missing reconnect choices");
        restore[1].IsChecked=false;
        if(!restoreChoices["review"].SetEquals(["DP-2~1"]))throw new InvalidOperationException("Could not leave a region free");
        await snapshot("-approval");
        ApplyDashboardReply(State(device));
        if(changeBar.IsVisible||applySplitPlan.IsEnabled)throw new InvalidOperationException("Dismissed approval still active");
        StoreLocalDraft();SwitchScreen(first);columnRatio.Text="1:2";
        if(columnPixels.Text!="640 / 1280 px"||!applySplitPlan.IsEnabled||loadSplitDraft.IsVisible)throw new InvalidOperationException("Draft or occupancy leaked between duplicate EDIDs");
        await snapshot("-receiver");
        ApplyDashboardReply(State(device with{Config=capable}));
        columnRatio.Text="1:1";rowRatio.Text="1:1";
        if(plan?.Slots.Length!=4 || !validForPlayback || !sharedLayout || !applySplitPlan.IsEnabled)throw new InvalidOperationException("Independent grid incorrectly limited to two enabled regions");
        await snapshot("-four");
        columnRatio.Text="1:2";rowRatio.Text="1";ApplyDashboardReply(State(device));
        SetShare(true);await ReviewChange(ChangeKind.Layout);
        if(!layoutNotice.IsVisible||layoutBar.IsVisible||pendingChange?.Command?.Action!="config-publish"||OwnedWindows.Count!=0)throw new InvalidOperationException("Missing inline publish preview");
        await snapshot("-publish");
        ApplyDashboardReply(State(device with{Outputs=[new("DP-1~1","in_use",null,true)]}));
        if(layoutNotice.IsVisible||applySplitPlan.IsEnabled)throw new InvalidOperationException("New occupation did not invalidate confirmation");
        ApplyDashboardReply(State(device));
        receiverName.Text=T("桌面副屏","Desk monitor");standby.SelectedIndex=1;
        await ReviewChange(ChangeKind.Device);
        if(pendingChange?.Command is not {Action:"config-save",Plan:null,Number:120} ||!deviceNotice.IsVisible)throw new InvalidOperationException("Device info carried a layout");
        CancelReview();
        void Accept(DesktopReceiver next,ChangeKind kind,bool kept=false)
        {writingEditor=true;try{AcceptEditorReply(State(next),kind,kept);}finally{writingEditor=false;}}
        device=device with {Config=config with{Revision=8,Name=receiverName.Text!},IdleSeconds=120};
        Accept(device,ChangeKind.Device);
        if(DeviceDirty||!ScreenDirty||columnPixels.Text!="640 / 1280 px"||!sharedLayout||staleEditor)throw new InvalidOperationException("Saving device info lost a pending grid");
        SwitchScreen(second);if(columnPixels.Text!="682 / 684 px"||staleEditor)throw new InvalidOperationException("Switching ports lost edits");
        SwitchScreen(first);PreviewAngle(90);
        if(mode.Width!=1080||rowPixels.Text!="640 / 1280 px"||!tryDirection.IsEnabled||applySplitPlan.IsEnabled)throw new InvalidOperationException("Rotation preview did not transform pixels");
        await ReviewChange(ChangeKind.Direction);if(pendingChange?.Command?.Number!=90)throw new InvalidOperationException("Wrong trial angle");CancelReview();
        var decision=WaitForDirectionAsync(2);
        await snapshot("-trial");
        if(!turnNotice.IsVisible||OwnedWindows.Count!=0 || splitFields.IsEnabled || await decision || turnNotice.IsVisible)throw new InvalidOperationException("Trial timeout was not inline");
        Accept(device,ChangeKind.Direction);
        if(mode!=wide||columnPixels.Text!="640 / 1280 px")throw new InvalidOperationException("Rollback lost screen draft");
        PreviewAngle(90);var keep=WaitForDirectionAsync(10);trialDecision!.TrySetResult(true);if(!await keep)throw new InvalidOperationException("Keep direction failed");
        var turned=first with{Current=new Mode(1080,1920,60),Rotation=90};
        device=device with{Displays=[turned,second],Config=device.Config! with{Revision=9},Generation=4};
        Accept(device,ChangeKind.Direction,true);
        if(TurnPending||!ScreenDirty||mode!=turned.Current||rowPixels.Text!="640 / 1280 px")throw new InvalidOperationException("Orientation confirmation committed or lost the preview");
        var layout=new PublishedLayout(plan!,new Dictionary<int,string>{{1,"a"},{2,"b"}},10);
        device=device with {Config=device.Config! with{Revision=10,Layouts=[layout]},Generation=5};
        Accept(device,ChangeKind.Layout);
        if(ScreenDirty||!sharedLayout||!editingReceiver||!settingsWorkspace.IsVisible)throw new InvalidOperationException("Publish navigated away or lost its result");
        preset.SelectedIndex=0;
        if(MakeRequest(ChangeKind.Layout,device)?.Action!="config-clear")throw new InvalidOperationException("Restoring a published screen did not use the receiver clear command");
        RestorePreviousGrid();
        if(plan?.Slots.Length!=2 || !sharedLayout)throw new InvalidOperationException("Undo did not restore the two published regions");
        rowRatio.Text="1:";SwitchScreen(second);if(activeDisplay?.Connector!="DP-1"||save.IsEnabled||applySplitPlan.IsEnabled)throw new InvalidOperationException("Invalid ratio was submitted or silently discarded");
        rowRatio.Text="1:1";ApplyDashboardReply(State(device with{Online=false}));
        if(!save.IsEnabled||applySplitPlan.IsEnabled)throw new InvalidOperationException("Offline editor actions inconsistent");
        ApplyDashboardReply(State(device with{Displays=[second],Generation=6}));
        if(!MissingScreen||!staleEditor||applySplitPlan.IsEnabled||!save.IsEnabled||activeDisplay?.Connector!="DP-1")throw new InvalidOperationException("Unplug reassigned an edit");
        await snapshot("-unplugged");
        ApplyDashboardReply(State(device with{Generation=7,Outputs=[]}));RebaseEditor();
        if(staleEditor||!ScreenDirty||rowPixels.Text!="960 / 960 px")throw new InvalidOperationException("Review on latest failed");
        await ReturnFromSettingsAsync();
        if(editingReceiver||!displayPage.IsVisible||detailKey!=source.Model.Id||displayFilter!=DisplayFilter.Available||workspace.Content!=originalContent)throw new InvalidOperationException("Return lost filter, detail, or page");
        await OpenReceiverSettingsAsync(devices.Single());
        if(activeDisplay?.Connector!="DP-1" || rowPixels.Text!="960 / 960 px")throw new InvalidOperationException("The selected screen or draft was lost on return");
        await ReturnFromSettingsAsync();
    }

    void Smoke(string report)
    {
        if (plan is null || canvas.Bounds.Width < 100 || visibleRows.Count != 2 || plan.Calculate(mode)[0].Width != 640)
            throw new InvalidOperationException("Default receiver and rendered 1:2 layout did not load.");
        var screenshot = Array.IndexOf(arguments, "--snapshot");
        if (screenshot >= 0 && screenshot + 1 < arguments.Length)
        {
            using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(Avalonia.PixelSize.FromSize(ClientSize, RenderScaling),
                new Avalonia.Vector(96 * RenderScaling, 96 * RenderScaling));
            image.Render(this);
            image.Save(arguments[screenshot + 1]);
        }
        var oldRow = visibleRows[1];
        columnRatio.Text = "0:2";
        EditRatio(true);
        if (save.IsEnabled || plan.Calculate(mode)[0].Width != 640)
            throw new InvalidOperationException("Malformed ratio changed the last valid layout.");
        columnRatio.Text = "2：4";
        EditRatio(true);
        if (!save.IsEnabled || preset.SelectedIndex != 2)
            throw new InvalidOperationException("Equivalent ratio failed to restore the preset.");
        ApplyRatio(true, [1, 1], true);
        if (columnPixels.Text != "960 / 960 px" || !ReferenceEquals(oldRow, visibleRows[1]))
            throw new InvalidOperationException("Moving the divider did not update dimensions in place.");
        preset.SelectedIndex = 6;
        if (visibleRows.Count != 9) throw new InvalidOperationException("Nine-grid did not load.");
        SelectRegion(1, false);
        SelectRegion(4, true);
        EditRegions(true);
        if (visibleRows.Count != 8) throw new InvalidOperationException("Selected regions did not merge.");
        EditRegions(false);
        if (visibleRows.Count != 9) throw new InvalidOperationException("Merged region did not separate.");
        preset.SelectedIndex=0;
        preset.SelectedIndex=SplitLayoutPresets.Sizes.Length;
        if(!rowRatio.IsEnabled || !columnRatio.IsEnabled || preset.SelectedIndex!=7)throw new InvalidOperationException("Custom mode did not unlock both axes from full screen");
        columnRatio.Text="1:";
        if(save.IsEnabled || visibleRows.Count!=1)throw new InvalidOperationException("Incomplete input changed the grid");
        rowRatio.Text="1：1";
        if(save.IsEnabled || visibleRows.Count!=2 || rowPixels.Text!="540 / 540 px")throw new InvalidOperationException("Invalid column blocked a valid row edit");
        columnRatio.Text="0.5 : 1 : 0.5";
        if(!save.IsEnabled || visibleRows.Count!=6 || columnPixels.Text!="480 / 960 / 480 px" || (int?)columnCount.SelectedItem!=3 || (int?)rowCount.SelectedItem!=2)
            throw new InvalidOperationException("Pasted ratios did not create a 3 by 2 grid");
        rowRatio.Text="1";columnRatio.Text="1";
        if(visibleRows.Count!=1 || preset.SelectedIndex!=7)throw new InvalidOperationException("Custom mode was lost during typing");
        columnCount.SelectedIndex=7;rowCount.SelectedIndex=7;
        if(visibleRows.Count!=64 || !visibleRows.ContainsKey(64) || columnRatio.Text!="1:1:1:1:1:1:1:1")throw new InvalidOperationException("8x8 count controls failed");
        columnRatio.Text="1:1:1:1:1:1:1:1:1";
        if(save.IsEnabled || visibleRows.Count!=64)throw new InvalidOperationException("Oversized grid was accepted");
        preset.SelectedIndex=6;
        columnRatio.Text = "1:";
        EditRatio(true);
        receivers.SelectedIndex = 1;
        if (mode.Width != 1366 || mode.Height != 768 || visibleRows.Count != 2)
            throw new InvalidOperationException("Selecting another receiver did not load its own preview.");
        receivers.SelectedIndex = 0;
        if (!save.IsEnabled || visibleRows.Count != 9)
            throw new InvalidOperationException("Switching away during an invalid edit lost the last valid plan.");
        SmokeDashboardUpdates();
        File.WriteAllText(report, "PASS: Avalonia live custom ratios from full screen, 8x8, invalid input, merging, receiver switching and in-place dashboard updates.");
    }

    void SmokeDashboardUpdates()
    {
        const string address = "192.0.2.20", id = "dashboard-test";
        var entry = new ReceiverEntry(id, address, "linux", false, 1920, 1080, "test-fingerprint", Paired: true);
        devices.Add(entry);
        inventory[id] = new DesktopReceiver(address, entry.Fingerprint!, id, entry.Platform, false, false, [], [], null, Online: true);
        RenderReceiverNavigation();
        var nav = receiverNavigation[id];

        var row = new DesktopDisplayRow("test-row", address, entry.Fingerprint!, "Debian", null, "DP-1",
            "1920 × 1080", "Decoder starting", "Starting", "#A4B9D3", "Details", "details",
            false, true, true, false, false);
        RenderRows([row]);
        var view = displayedRows[row.Key];
        var updatedRow = row with { OutputText = "1366 × 768", Details = "Decoder ready", Status = "Connected", StatusColor = "#76EAD4", Checked = true };
        RenderRows([updatedRow]);
        receiverFilter = address;
        inventory[id] = inventory[id] with { Outputs = [new DesktopOutput("DP-1", "streaming", null, false)], Requested = true };
        RenderReceiverNavigation();
        if (!ReferenceEquals(view, displayedRows[row.Key]) || view.Box.IsChecked != true || view.Model != updatedRow ||
            !ReferenceEquals(nav, receiverNavigation[id]) || nav.Disconnect?.IsEnabled != true || !Equals(nav.Button.Background, SelectedBrush))
            throw new InvalidOperationException("A dashboard update replaced a stable control or failed to refresh its state.");
    }
}
