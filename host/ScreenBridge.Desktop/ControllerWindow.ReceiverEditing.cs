using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    sealed record ListState(DisplayFilter Filter,string? Detail,Vector Offset,bool Expanded);
    ListState? allListState,editorOrigin;
    Control? editorOriginFocus;
    ReceiverEntry? previousSelection;
    ListState CaptureListState()=>new(displayFilter,detailKey,listScroll.Offset,planExpanded);
    void RestoreListState(ListState state,Control? focus=null)
    {
        displayFilter=state.Filter;detailKey=state.Detail;planExpanded=state.Expanded;
        UpdateCompactPanel();RenderDashboard();
        Dispatcher.UIThread.Post(()=>{
            if(editingReceiver||workspace.Content!=dashboardPage)return;
            if(focus?.IsEffectivelyVisible==true && focus.IsAttachedToVisualTree())focus.Focus();
            else if(state.Detail!=null && groupsShown.TryGetValue(state.Detail,out var row))row.Details.Focus();
            listScroll.Offset=state.Offset;
        },DispatcherPriority.Loaded);
    }

    readonly record struct ScreenKey(string Connector,string Edid)
    {
        internal static ScreenKey From(DisplayInfo screen)=>new(screen.Connector,(screen.EdidSha256??"").ToUpperInvariant());
    }
    sealed record EditVersion(string? Epoch,long? Revision,long Generation)
    {
        internal static EditVersion Of(DesktopReceiver? device)=>new(device?.Config?.Epoch,device?.Config?.Revision,device?.Generation??0);
    }
    sealed record ScreenWork(DisplayInfo Screen,DisplaySplitPlan Layout,int Angle,bool Shared,EditVersion Version,
        string Columns,string Rows,bool ColumnsValid,bool RowsValid,bool Custom,int[] Highlighted,DisplaySplitPlan? Undo);
    sealed class ReceiverWork
    {
        internal readonly Dictionary<ScreenKey,ScreenWork> Screens=[];
        internal DisplayInfo? Last;
        internal Vector Offset;
        internal string? Name;
        internal int? Idle;
        internal EditVersion? Version;
    }
    readonly Dictionary<string,ReceiverWork> receiverEdits=new(StringComparer.Ordinal);
    readonly Dictionary<ScreenKey,Button> portButtons=[];
    ReceiverWork work=new();
    DesktopReceiver? basis;
    DisplaySplitPlan? originalPlan,undoPlan;
    bool sharedLayout,originalShared,loadingEditor,staleEditor,writingEditor;
    int previewAngle;
    Draft? fileDraft;
    DesktopReceiver? EditorReceiver=>selected is {} entry ? inventory.GetValueOrDefault(entry.Id) : null;
    bool DeviceDirty=>basis?.Config is {} config && receiverName.Text!=config.Name ||
        basis?.IdleSeconds is not null && standby.SelectedIndex>=0 && IdleIntervals[standby.SelectedIndex]!=basis.IdleSeconds;
    bool TurnPending=>activeDisplay is {} d && previewAngle!=d.Rotation;
    bool ScreenDirty=>plan!=null && (TurnPending || !columnsValid || !rowsValid || originalPlan==null ||
        !plan.SameLayout(originalPlan) || plan.Slots.Length>1 && sharedLayout!=originalShared);
    bool MissingScreen=>activeDisplay is {} screen && selected?.Paired==true && EditorReceiver?.Displays.Any(d=>SameScreen(d,screen))!=true;
    bool MatchesBasis(DesktopReceiver? receiver)=>EditVersion.Of(basis)==EditVersion.Of(receiver) &&
        (activeDisplay==null || receiver?.Displays.Any(d=>SameScreen(d,activeDisplay) && d.Current==activeDisplay.Current && d.Rotation==activeDisplay.Rotation)==true);

    Task OpenReceiverSettingsAsync(ReceiverEntry entry,DisplayInfo? target=null,Control? focus=null)
    {
        if(operation!=null || closing || !devices.Any(item=>item.Id==entry.Id))return Task.CompletedTask;
        LeaveReceiverTools();
        if(!editingReceiver)
        {
            editorOrigin=CaptureListState();editorOriginFocus=focus??receiverNavigation.GetValueOrDefault(entry.Id)?.Button;
            previousSelection=selected;
        }
        else CacheEditor();
        selected=entry;editingReceiver=true;resizeReceiverNavigation?.Invoke();
        if(!receiverEdits.TryGetValue(entry.Id,out var saved))receiverEdits[entry.Id]=saved=new();
        work=saved;basis=EditorReceiver;activeDisplay=null;plan=null;
        CancelReview();SetEditorResult(null);displayPage.IsVisible=false;settingsWorkspace.IsVisible=true;
        workspace.Content=dashboardPage;
        LoadDeviceFields(true);
        DisplayInfo? screen=target??work.Last;
        if(!entry.Paired && !OperatingSystem.IsWindows())
        {
            var draft=ReadDraft(entry.Id);
            var preview=new Mode(draft?.Width??entry.Width,draft?.Height??entry.Height,60);
            screen=new DisplayInfo("preview",0,0,preview,[preview],Active:true);
        }
        if(screen==null && basis?.Displays.Length==1)screen=basis.Displays[0];
        LoadEditorScreen(screen);
        editorScroll.Offset=default;RenderReceiverNavigation();
        var offset=work.Offset;
        Dispatcher.UIThread.Post(()=>{if(editingReceiver && selected?.Id==entry.Id && target==null)editorScroll.Offset=offset;},DispatcherPriority.Loaded);
        return Task.CompletedTask;
    }

    void LeaveReceiverEditor()
    {
        if(!editingReceiver)return;
        work.Offset=editorScroll.Offset;CacheEditor();CancelReview();editingReceiver=false;resizeReceiverNavigation?.Invoke();
        settingsWorkspace.IsVisible=false;displayPage.IsVisible=true;
        selected=previousSelection==null?null:devices.FirstOrDefault(item=>item.Id==previousSelection.Id);
        activeDisplay=selected==null?null:inventory.GetValueOrDefault(selected.Id)?.Displays.FirstOrDefault();
        previousSelection=null;
    }

    Task ReturnFromSettingsAsync()
    {
        if(operation!=null || !editingReceiver)return Task.CompletedTask;
        LeaveReceiverEditor();
        if(editorOrigin!=null)RestoreListState(editorOrigin,editorOriginFocus);else RenderDashboard();
        editorOrigin=null;editorOriginFocus=null;
        return Task.CompletedTask;
    }

    void CacheEditor()
    {
        if(!editingReceiver||loadingEditor)return;
        CacheScreen();
        work.Name=basis?.Config is {} config && receiverName.Text!=config.Name?receiverName.Text:null;
        work.Idle=basis?.IdleSeconds!=null && standby.SelectedIndex>=0 && IdleIntervals[standby.SelectedIndex]!=basis.IdleSeconds
            ? IdleIntervals[standby.SelectedIndex]:null;
        if(!DeviceDirty)work.Version=null;
        else work.Version??=EditVersion.Of(basis);
    }
    void CacheScreen()
    {
        if(activeDisplay is not {} screen || plan==null)return;
        var key=ScreenKey.From(screen);
        work.Last=screen;
        if(!ScreenDirty){work.Screens.Remove(key);return;}
        var version=staleEditor && work.Screens.TryGetValue(key,out var old)?old.Version:EditVersion.Of(basis);
        work.Screens[key]=new(screen,plan,previewAngle,sharedLayout,version,columnRatio.Text??"",rowRatio.Text??"",
            columnsValid,rowsValid,customGrid,highlighted.ToArray(),undoPlan);
    }
    void LoadDeviceFields(bool preserve)
    {
        loadingEditor=true;
        try
        {
            var config=basis?.Config;
            baseFields.IsVisible=config!=null || basis?.Tools?.LegacyPower==true && basis.IdleSeconds!=null;
            deviceNameField.IsVisible=config!=null;
            standbyField.IsVisible=basis?.IdleSeconds!=null;
            receiverName.Watermark=selected==null?"":PlatformName(selected.Platform);
            receiverName.Text=(preserve?work.Name:null)??config?.Name??"";
            standby.SelectedIndex=Array.IndexOf(IdleIntervals,(preserve?work.Idle:null)??basis?.IdleSeconds??-1);
        }
        finally{loadingEditor=false;}
    }
    void DeviceFieldChanged()
    {
        if(loadingEditor||!editingReceiver)return;
        CancelReview();SetEditorResult(null);UpdateEditorActions();
    }

    static DisplaySplitPlan CurrentLayout(DesktopReceiver? receiver,DisplayInfo screen,out bool shared)
    {
        var layout=receiver?.Config?.Layouts?.FirstOrDefault(item=>item.Plan.Matches(screen));
        shared=layout is {Private:false} || layout==null && receiver?.Config?.CanShare==true;
        return layout?.Plan??(receiver?.SavedSplit is {} saved && saved.Matches(screen)?saved:DisplaySplitPlan.Create(screen,1,1));
    }
    void SwitchScreen(DisplayInfo screen)
    {
        if(operation!=null || !editingReceiver || activeDisplay!=null && SameScreen(activeDisplay,screen))return;
        if(!columnsValid||!rowsValid){SetEditorResult(T("请先修正比例或还原当前布局。","Correct the ratio or reset the preview first."),true);return;}
        CacheEditor();CancelReview();SetEditorResult(null);
        if(!DeviceDirty){basis=EditorReceiver;LoadDeviceFields(false);}
        LoadEditorScreen(screen);editorScroll.Offset=default;
    }
    void LoadEditorScreen(DisplayInfo? requested,bool restore=true)
    {
        loadingEditor=true;
        try
        {
            var device=EditorReceiver;
            var current=requested==null?null:device?.Displays.FirstOrDefault(d=>SameScreen(d,requested));
            var cached=restore && requested!=null?work.Screens.GetValueOrDefault(ScreenKey.From(requested)):null;
            activeDisplay=cached?.Screen??current??requested;
            highlighted.Clear();undoPlan=cached?.Undo;columnsValid=rowsValid=true;fileDraft=null;
            staleEditor=work.Version!=null && work.Version!=EditVersion.Of(device) || cached!=null && cached.Version!=EditVersion.Of(device);
            if(activeDisplay is not {} screen || screen.Current.Width<2 || screen.Current.Height<2)
            {
                activeDisplay=null;
                originalPlan=plan=null;previewAngle=0;sharedLayout=originalShared=false;
            }
            else
            {
                work.Last=screen;
                originalPlan=CurrentLayout(device,screen,out originalShared);
                sharedLayout=cached?.Shared??originalShared;
                previewAngle=cached?.Angle??screen.Rotation;
                mode=PreviewMode(screen,previewAngle);
                if(mode.Width<2 || mode.Height<2)
                {
                    activeDisplay=null;originalPlan=plan=null;previewAngle=0;sharedLayout=originalShared=false;
                }
                else
                {
                    plan=cached?.Layout??originalPlan;
                    try{plan.Calculate(mode);}
                    catch(ArgumentException){plan=DisplaySplitPlan.Create(screen,1,1);staleEditor=true;}
                    orientation.ItemsSource=Enumerable.Range(0,4).Select(i=>AngleLabel(screen,i*90)).ToArray();
                    orientation.SelectedIndex=previewAngle/90;
                    fileDraft=ReadScreenDraft(screen);
                    if(cached!=null)highlighted.UnionWith(cached.Highlighted);
                    if(!OperatingSystem.IsWindows())
                    {
                        updating=true;width.Value=mode.Width;height.Value=mode.Height;
                        width.IsEnabled=height.IsEnabled=selected?.Paired!=true;updating=false;
                    }
                    RefreshLayout(writeInputs:true);
                    if(cached!=null)
                    {
                        updating=true;columnRatio.Text=cached.Columns;rowRatio.Text=cached.Rows;updating=false;
                        columnsValid=cached.ColumnsValid;rowsValid=cached.RowsValid;customGrid=cached.Custom;
                    }
                }
            }
            staleEditor|=selected?.Paired==true && !MatchesBasis(device);
        }
        finally{loadingEditor=false;}
        RefreshEditorView();
    }
    void RefreshEditorView()
    {
        if(!editingReceiver||loadingEditor)return;
        if(plan!=null)RefreshLayout();else UpdateEditorActions();
    }
    void RefreshOpenConfiguration()
    {
        if(!editingReceiver || loadingEditor || writingEditor || trialDecision!=null || selected==null)return;
        if(devices.FirstOrDefault(item=>item.Id==selected.Id) is {} current)selected=current;
        var receiver=EditorReceiver;
        if(selected.Paired && !MatchesBasis(receiver))
        {
            CancelReview();
            if(ScreenDirty || DeviceDirty || MissingScreen || receiver==null)staleEditor=true;
            else
            {
                basis=receiver;LoadDeviceFields(false);
                LoadEditorScreen(activeDisplay??(receiver.Displays.Length==1?receiver.Displays[0]:null),false);
                return;
            }
        }
        // A poll may change output ownership without modifying the configuration revision.
        if(pendingChange is {} review && (!CanSubmit(review.Kind)||review.Kind is ChangeKind.Direction or ChangeKind.Layout && review.LocalRoutes!=LocalRoutes ||
            review.Kind==ChangeKind.Layout && (review.Occupied!=Occupied || review.Routes!=LayoutRouteKey)))CancelReview();
        if(basis!=null && receiver!=null && (basis.SplitBudget!=receiver.SplitBudget || basis.SplitWidth!=receiver.SplitWidth ||
            basis.SplitHeight!=receiver.SplitHeight || basis.Config?.MaxGridAxis!=receiver.Config?.MaxGridAxis ||
            basis.Config?.RegionCapacity!=receiver.Config?.RegionCapacity) && !staleEditor)
        {
            basis=receiver;
            if(plan!=null)RefreshLayout();
        }
        UpdateEditorActions();
    }
    void RebaseEditor()
    {
        var latest=EditorReceiver;
        if(latest==null || MissingScreen || activeDisplay is {} screen && !latest.Displays.Any(d=>SameScreen(d,screen)&&d.Current==screen.Current&&d.Rotation==screen.Rotation))return;
        CacheEditor();basis=latest;work.Version=work.Name!=null||work.Idle!=null?EditVersion.Of(latest):null;
        if(activeDisplay is {} d && work.Screens.TryGetValue(ScreenKey.From(d),out var cached))
            work.Screens[ScreenKey.From(d)]=cached with{Version=EditVersion.Of(latest)};
        LoadDeviceFields(true);LoadEditorScreen(activeDisplay);
        SetEditorResult(T("已对照最新配置保留编辑，请核对后再提交。","Edits retained against the latest settings. Review before applying."));
    }
    void ReloadEditor()
    {
        basis=EditorReceiver;work.Name=null;work.Idle=null;work.Version=null;
        if(activeDisplay is {} d)work.Screens.Remove(ScreenKey.From(d));
        var screen=MissingScreen?null:activeDisplay;
        work.Last=screen;LoadDeviceFields(false);LoadEditorScreen(screen,false);SetEditorResult(null);
    }
    void ResetScreenEdit()
    {
        if(operation!=null||activeDisplay==null||MissingScreen)return;
        CancelReview();work.Screens.Remove(ScreenKey.From(activeDisplay));SetEditorResult(null);
        LoadEditorScreen(activeDisplay,false);
    }
    static Mode PreviewMode(DisplayInfo display,int angle)=> (angle-display.Rotation)%180==0?display.Current:
        new Mode(display.Current.Height,display.Current.Width,display.Current.Rate);
    void PreviewAngle(int angle)
    {
        if(activeDisplay is not {} screen || plan==null || angle==previewAngle)return;
        var next=plan.Rotate(angle-previewAngle);var nextMode=PreviewMode(screen,angle);
        try{next.Calculate(nextMode);}
        catch(ArgumentException){SetEditorResult(T("该方向下分区过小。","Regions too small at this orientation."),true);SetAngleControl();return;}
        CancelReview();undoPlan=null;previewAngle=angle;mode=nextMode;plan=next;SetAngleControl();
        highlighted.Clear();SetEditorResult(null);RefreshLayout(writeInputs:true);
    }
    void SetAngleControl(){loadingEditor=true;orientation.SelectedIndex=previewAngle/90;loadingEditor=false;}
    void SyncScopeChoice()
    {
        privateScope.IsChecked=!sharedLayout;
        sharedScope.IsChecked=sharedLayout;
    }

    void SetShare(bool shared)
    {
        if (!scopeSelector.IsEffectivelyVisible || !privateScope.IsEffectivelyEnabled || operation!=null || shared==sharedLayout)
        {
            SyncScopeChoice();
            return;
        }
        CancelReview(); sharedLayout=shared; SetEditorResult(null); UpdateEditorActions();
    }
    void RestorePreviousGrid()
    {
        if(undoPlan==null || operation!=null)return;
        plan=undoPlan;undoPlan=null;highlighted.Clear();columnsValid=rowsValid=true;RefreshLayout(writeInputs:true);
    }

    // A local draft is keyed by paired identity + connector + EDID, never by address alone.
    string ScreenDraftPath(DisplayInfo screen)
    {
        var key=ScreenKey.From(screen);
        var digest=SHA256.HashData(Encoding.UTF8.GetBytes($"{selected!.Id}\0{key.Connector}\0{key.Edid}"));
        return Path.Combine(draftRoot,Convert.ToHexString(digest)+".json");
    }
    Draft? ReadScreenDraft(DisplayInfo screen)
    {
        if(!UseDiskDrafts)return null;
        try
        {
            var path=ScreenDraftPath(screen);
            var stored=recentDrafts.TryGetValue(path,out var recent)?recent:ReadDraftFile(path);
            if(stored?.Plan.Matches(screen)==true)return stored;
            if(selected is {Paired:false} entry)return ReadDraft(entry.Id);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or ArgumentException){}
        return null;
    }
    readonly Dictionary<string,Draft?> recentDrafts=new();
    readonly Dictionary<string,CancellationTokenSource> pendingDrafts=new();
    readonly SemaphoreSlim draftWriter=new(1,1);
    async Task FlushPendingDraftsAsync()
    {
        if(!UseDiskDrafts || pendingDrafts.Count==0)return;
        var entries=pendingDrafts.Keys.ToArray();
        foreach(var path in entries)
        {
            if(pendingDrafts.Remove(path,out var stop))
            {
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            }
            var draft=recentDrafts.GetValueOrDefault(path);
            await draftWriter.WaitAsync();
            try
            {
                await Task.Run(()=>{
                    if(draft==null){if(File.Exists(path))File.Delete(path);return;}
                    var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try{Directory.CreateDirectory(draftRoot);File.WriteAllText(temp,JsonSerializer.Serialize(draft));File.Move(temp,path,true);}
                    finally{if(File.Exists(temp))File.Delete(temp);}
                });
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                var msg = T($"本地草稿保存失败：{error.Message}", $"Could not save local draft: {error.Message}");
                SetEditorResult(msg);
                dashboardStatus.Text = msg;
            }
            finally{draftWriter.Release();}
        }
    }
    void QueueScreenDraft()
    {
        if(!UseDiskDrafts||!ScreenDirty||!ValidAxes||TurnPending||loadingEditor||writingEditor||plan==null||activeDisplay==null||selected==null)return;
        if(fileDraft is {} prior && ReferenceEquals(prior.Plan,plan)&&prior.Shared==sharedLayout && prior.Rotation==previewAngle)return;
        fileDraft=new Draft(mode.Width,mode.Height,plan,previewAngle,sharedLayout);
        ScheduleDraft(ScreenDraftPath(activeDisplay),fileDraft);
    }
    void DiscardScreenDraft()
    {
        fileDraft=null;
        if(UseDiskDrafts && activeDisplay!=null && selected!=null)ScheduleDraft(ScreenDraftPath(activeDisplay),null);
    }
    void ScheduleDraft(string path,Draft? draft)
    {
        recentDrafts[path]=draft;
        if(pendingDrafts.Remove(path,out var previous))previous.Cancel();
        var stop=new CancellationTokenSource();pendingDrafts[path]=stop;
        _=WriteDraftAsync(path,draft,stop);
    }
    async Task WriteDraftAsync(string path,Draft? draft,CancellationTokenSource stop)
    {
        try
        {
            if(draft!=null)await Task.Delay(350,stop.Token);
            await draftWriter.WaitAsync(stop.Token);
            try
            {
                await Task.Run(()=>{
                    if(draft==null){if(File.Exists(path))File.Delete(path);return;}
                    var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try{Directory.CreateDirectory(draftRoot);File.WriteAllText(temp,JsonSerializer.Serialize(draft));File.Move(temp,path,true);}
                    finally{if(File.Exists(temp))File.Delete(temp);}
                },stop.Token);
            }
            finally{draftWriter.Release();}
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested){}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {
            if(draft!=null && editingReceiver && selected!=null && activeDisplay!=null && ScreenDraftPath(activeDisplay)==path)
                SetEditorResult(T("草稿未能写入磁盘，本次编辑仍保留。","Could not save the draft. Edits are kept in this session."),true);
        }
        finally{if(pendingDrafts.GetValueOrDefault(path)==stop)pendingDrafts.Remove(path);stop.Dispose();}
    }
    void StoreLocalDraft()
    {
        if(plan==null||activeDisplay==null||!columnsValid||!rowsValid||TurnPending)return;
        var draft=new Draft(mode.Width,mode.Height,plan,previewAngle,sharedLayout);
        if(UseDiskDrafts)ScheduleDraft(ScreenDraftPath(activeDisplay),draft);
        fileDraft=draft;loadSplitDraft.IsVisible=true;
        SetEditorResult(T("已保存本机草稿，下次载入时将重新校验。","Local draft saved. It will be validated when loaded."));
    }
}
