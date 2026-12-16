using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    readonly CancellationTokenSource _configurationLifetime=new();
    readonly HashSet<BoxClient> _configurationWatchers=[];
    sealed record PendingRotation(string TrialId, BoxStatus Before, DisplayInfo Display, int TargetAngle, ReceiverPreferences? Resume);
    readonly Dictionary<BoxClient,PendingRotation> _pendingRotations=[];
    readonly Dictionary<string,ReceiverPreferences> _pendingRotationResumes=new(StringComparer.Ordinal);
    readonly Dictionary<string,HashSet<string>> _releasedRegions=new(StringComparer.Ordinal);
    readonly Dictionary<string,HashSet<OutputSelection>> _temporaryRegions=new(StringComparer.Ordinal);

    static bool UseSharedLease(BoxInfo info, BoxStatus? status) =>
        info.PerOutputSharing || status?.UsesPublishedLayout == true;

    // Immediate actions override only the running session. Never write them into a saved plan.
    internal static OutputSelection[] SessionSelection(OutputSelection[] selected,HashSet<string>? released,
        IEnumerable<OutputSelection>? temporary,OutputSelection[]? active)
    {
        var retained=selected.Where(item=>item.RegionId is null || released?.Contains(item.RegionId)!=true);
        var extras=(temporary??[]).Where(item=>item.RegionId!=null && active?.Contains(item)==true);
        return retained.Concat(extras).Distinct().ToArray();
    }

    OutputSelection[] SessionSelection(string address,OutputSelection[] selected)=>SessionSelection(selected,
        _releasedRegions.GetValueOrDefault(address),_temporaryRegions.GetValueOrDefault(address),_outputControllers[address].LivePreferences?.Selected);

    string? RegionOverride(UnifiedDisplayRow row)
    {
        if(row.Selection is not {RegionId:{} region} selection)return null;
        if(row.Checked && _releasedRegions.GetValueOrDefault(row.Address)?.Contains(region)==true)return "released";
        if(!row.Checked && _temporaryRegions.GetValueOrDefault(row.Address)?.Contains(selection)==true &&
           _outputControllers[row.Address].LivePreferences?.Selected?.Contains(selection)==true)return "temporary";
        return null;
    }

    static bool OlderConfiguration(BoxStatus incoming,BoxStatus? current)
    {
        if(incoming.Config is not {} next || current?.Config is not {} previous || previous.Epoch!=next.Epoch)return false;
        if(next.Revision!=previous.Revision)return next.Revision<previous.Revision;
        var before=previous.Cursor.Split('-');var after=next.Cursor.Split('-');
        return before.Length==2&&after.Length==2&&before[0]==after[0]&&long.TryParse(before[1],out var oldValue)&&long.TryParse(after[1],out var value)&&value<oldValue;
    }

    void TrackReceiverConfiguration(BoxClient client,BoxStatus status)
    {
        if(!IsHandleCreated || _cleanedUp || status.Config is null || !_configurationWatchers.Add(client))return;
        _=WatchReceiverConfiguration(client,status.Config.Cursor,_configurationLifetime.Token);
    }

    async Task WatchReceiverConfiguration(BoxClient client,string cursor,CancellationToken stop)
    {
        var address=client.Address.ToString();
        var fastNullStreak=0;
        try
        {
            while(!stop.IsCancellationRequested && _pairedReceivers.GetValueOrDefault(address)==client)
            {
                var previous=_inventories.GetValueOrDefault(address);
                var started=Environment.TickCount64;
                var snapshot=await client.WatchConfiguration(cursor,stop);
                if(stop.IsCancellationRequested || IsDisposed || _pairedReceivers.GetValueOrDefault(address)!=client)return;
                if(snapshot is null)
                {
                    fastNullStreak=Environment.TickCount64-started<1_000?Math.Min(fastNullStreak+1,6):0;
                    if(fastNullStreak>0)await Task.Delay(Math.Min(250*fastNullStreak,2_000),stop);
                    continue;
                }
                fastNullStreak=0;
                if(!snapshot.Paired || snapshot.Config is null || snapshot.DeviceId!=previous?.DeviceId)return;
                var current=_inventories.GetValueOrDefault(address);
                if(current!=previous && current?.Config is {} refreshed && (refreshed.Epoch!=snapshot.Config.Epoch || refreshed.Cursor==snapshot.Config.Cursor || OlderConfiguration(snapshot,current))){cursor=refreshed.Cursor;continue;}
                cursor=snapshot.Config.Cursor;
                while(_busy && !stop.IsCancellationRequested)await Task.Delay(50,stop);
                if(stop.IsCancellationRequested || IsDisposed || _pairedReceivers.GetValueOrDefault(address)!=client)return;
                current=_inventories.GetValueOrDefault(address);
                if(current?.Config is {} afterBusy && (afterBusy.Epoch!=snapshot.Config.Epoch || afterBusy.Cursor==snapshot.Config.Cursor || OlderConfiguration(snapshot,current)))
                {
                    if(afterBusy.Epoch!=snapshot.Config.Epoch)cursor=afterBusy.Cursor;
                    continue;
                }
                if(_outputControllers.TryGetValue(address,out var ctrl))
                    ctrl.PruneUnapprovedLayoutRegions(client,snapshot,_handledLayoutChanges);
                _inventories[address]=snapshot;
                if(_client==client)_box=snapshot;
                _offlineReceivers.Remove(address);
                UpdateOutputList();
                await Task.Delay(120,stop);
            }
        }
        catch(Exception error) when(error is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException) { }
        finally {_configurationWatchers.Remove(client);}
    }

    async Task<DesktopReply> ChangeReceiverConfiguration(DesktopCommand command,CancellationToken cancellation)
    {
        var client=RequireDesktopReceiver(command);
        var address=client.Address.ToString();
        var previous=_inventories.GetValueOrDefault(address);
        if(previous?.Config is null)throw new BoxRequestException("PLAYBACK_UNAVAILABLE");
        if(command.DeviceId!=null && previous.DeviceId!=command.DeviceId)throw new BoxRequestException("DISPLAY_CHANGED");
        if(command.Action=="config-resume")return await ResumeChangedPanel(client,command,cancellation);
        if(command.Action is "config-request" or "config-approve" or "config-reject" or "config-cancel")
        {
            if(!previous.Config.LayoutApproval)throw new BoxRequestException("LAYOUT_IN_USE");
            var updated=await client.LayoutDecision(command,cancellation);
            if(updated.DeviceId!=previous.DeviceId || updated.Config==null)throw new BoxRequestException("DISPLAY_CHANGED");
            if(!OlderConfiguration(updated,_inventories.GetValueOrDefault(address)))_inventories[address]=updated;
            if(client==_client)_box=_inventories[address];
            UpdateOutputList();
            return ReadDesktopDashboard();
        }
        if(command.Action=="config-trial")return await BeginDirectionTrial(client,command,cancellation);
        var finishing=command.Action is "config-confirm" or "config-revert";
        PendingRotation? pending=null;
        var expired=false;
        BoxStatus next;
        if(finishing)
        {
            if(!_pendingRotations.TryGetValue(client,out pending) || pending.TrialId!=command.TrialId)
                throw new BoxRequestException("TRIAL_EXPIRED");
            try
            {
                next=await client.FinishDirection(pending.TrialId,command.Action=="config-confirm",cancellation);
                _pendingRotations.Remove(client);
            }
            catch(BoxRequestException error) when(error.Code=="TRIAL_EXPIRED")
            {
                // The receiver's timer starts before the UI countdown. Rollback can still be
                // probing the display when our command arrives. Verify it before resuming.
                expired=true;
                var deadline=Environment.TickCount64+5000;
                do
                {
                    next=await ReadInventory(client,cancellation);
                    if(next.Config?.Rotating is null)break;
                    await Task.Delay(200,cancellation);
                }while(Environment.TickCount64<deadline);
                var confirmed=command.Action=="config-confirm" && VerifiedRotationConfirmed(pending.Before,pending.Display,pending.TargetAngle,next);
                var rolledBack=VerifiedRotationRollback(pending.Before,pending.Display,next);
                if(confirmed)
                {
                    expired=false;
                    _pendingRotations.Remove(client);
                }
                else if(rolledBack)
                {
                    _pendingRotations.Remove(client);
                }
                else
                {
                    if(next.Config?.Rotating is null)
                    {
                        _pendingRotations.Remove(client);
                        if(pending.Resume is not null)
                        {
                            _pendingRotationResumes[address]=pending.Resume;
                            _resumePending.Add(address);
                        }
                    }
                    throw;
                }
            }
            catch(Exception error) when(error is HttpRequestException or IOException or OperationCanceledException)
            {
                if(pending.Resume is not null)
                {
                    _pendingRotationResumes[address]=pending.Resume;
                    _resumePending.Add(address);
                }
                throw;
            }
        }
        else if(command.Action is "config-save" or "config-publish" or "config-private" or "config-clear")
        {
            if(command.Action!="config-save" && _preferences.Read(client).RequestedSplit(previous) is {} activeSplit &&
               activeSplit.Connector!=command.Connector)
                throw new InvalidOperationException(Text("请先将此设备另一块屏上的旧版私有分屏恢复为整屏。","Restore the legacy private split on the other display first."));
            next=await client.EditReceiver(command,cancellation);
        }
        else throw new BoxRequestException("INVALID_REQUEST");
        if(next.Config is null||next.DeviceId!=previous.DeviceId)throw new BoxRequestException("DISPLAY_CHANGED");
        if(!OlderConfiguration(next,_inventories.GetValueOrDefault(address)))_inventories[address]=next;
        if(client==_client)_box=_inventories[address];
        if(command.Action is "config-private" or "config-publish" or "config-clear")
        {
            var prefs=_preferences.Read(client);
            var other=(prefs.Selected??[]).Where(item=>item.Connector!=command.Connector&&!item.Connector.StartsWith(command.Connector+"~",StringComparison.Ordinal)).ToList();
            if(command.Action=="config-private" && next.Config.RegionCapacity==0)other.AddRange((next.Published??[]).Where(item=>item.Parent==command.Connector).Select(OutputSelection.From));
            else if(command.Action is "config-publish" or "config-private")other.AddRange((prefs.Selected??[]).Where(item=>item.RegionId!=null && item.Resolve(next.Published??[])?.Parent==command.Connector));
            if(command.Action=="config-clear")other.AddRange(SplitParents(next).Where(item=>item.Connector==command.Connector).Select(OutputSelection.From));
            var savedSelection=other.ToArray();
            _preferences.Save(client,prefs with {Selected=savedSelection,UseSplit=false,ActiveSplitPlan=null});
            if(_drafts.TryGetValue(client.Fingerprint,out var draft))
            {
                var updatedDraft=draft.Where(item=>item.Connector!=command.Connector&&!item.Connector.StartsWith(command.Connector+"~",StringComparison.Ordinal))
                    .Concat(other.Where(item=>item.Connector==command.Connector||item.Connector.StartsWith(command.Connector+"~",StringComparison.Ordinal))).ToArray();
                if(updatedDraft.ToHashSet().SetEquals(savedSelection))_drafts.Remove(client.Fingerprint);
                else _drafts[client.Fingerprint]=updatedDraft;
            }
        }
        var preparationNeeded = false;
        try
        {
            if(pending!=null && !expired && command.Action=="config-confirm")
            {
                var panel=SplitParents(next).SingleOrDefault(d=>d.Connector==pending.Display.Connector &&
                    StringComparer.OrdinalIgnoreCase.Equals(d.EdidSha256,pending.Display.EdidSha256))??throw new BoxRequestException("DISPLAY_CHANGED");
                var delta=panel.Rotation-pending.Display.Rotation;
                var saved=_preferences.Read(client);
                var rotated=RotateActiveLayout(saved,panel,delta);
                if(rotated!=saved)_preferences.Save(client,rotated);
                if(pending.Resume is {} running)pending=pending with{Resume=RotateActiveLayout(running,panel,delta)};
            }
            if(pending?.Resume is {} resume)
            {
                try
                {
                    await ResumeReceiverStreams(client,resume,cancellation);
                    _pendingRotationResumes.Remove(address);
                }
                catch (DisplayPreparationRequiredException)
                {
                    // Confirmed rotation (e.g., portrait 90°/270°) may require adding a new virtual display mode via Connect authorization.
                    _pendingRotationResumes.Remove(address);
                    _resumePending.Remove(address);
                    preparationNeeded = true;
                }
                catch
                {
                    _pendingRotationResumes[address]=resume;
                    _resumePending.Add(address);
                    throw;
                }
            }
        }
        finally { UpdateOutputList(); }
        if(expired && command.Action=="config-confirm")throw new BoxRequestException("TRIAL_EXPIRED");
        if(preparationNeeded)
            SetStatus(()=>Text("接收端方向已确认。Windows 虚拟屏需要添加新方向显示模式，请返回主界面点击「连接」按提示授权添加。",
                "Receiver orientation confirmed. Select Connect on the dashboard to authorize adding the new display mode."));
        else
            SetStatus(()=>Text("接收端已确认，其他已配对电脑将自动同步。","Receiver confirmed. Paired computers will sync automatically."));
        return ReadDesktopDashboard();
    }

    internal static ReceiverPreferences RotateActiveLayout(ReceiverPreferences prefs,DisplayInfo screen,int delta)
    {
        if(delta==0 || !prefs.UseSplit || prefs.ActiveSplitPlan is not {} layout || !layout.Matches(screen))return prefs;
        return prefs with {ActiveSplitPlan=layout.Rotate(delta)};
    }

    internal static bool VerifiedRotationConfirmed(BoxStatus before,DisplayInfo original,int targetAngle,BoxStatus current)
    {
        var delta=(targetAngle-original.Rotation+360)%360;
        var expectW=delta%180==0?original.Current.Width:original.Current.Height;
        var expectH=delta%180==0?original.Current.Height:original.Current.Width;
        return current.Paired && current.DeviceId==before.DeviceId && before.Config is {} prior &&
            current.Config is {Rotating:null} config && config.Epoch==prior.Epoch && config.Revision>prior.Revision &&
            SplitParents(current).Any(d=>d.Connector==original.Connector &&
                StringComparer.OrdinalIgnoreCase.Equals(d.EdidSha256??"",original.EdidSha256??"") &&
                d.Rotation==targetAngle && d.Current.Width==expectW && d.Current.Height==expectH);
    }

    internal static bool VerifiedRotationRollback(BoxStatus before,DisplayInfo original,BoxStatus current) =>
        current.Paired && current.DeviceId==before.DeviceId && before.Config is {} prior &&
        current.Config is {Rotating:null} config && config.Epoch==prior.Epoch && config.Revision==prior.Revision &&
        current.LastError!="ORIENTATION_RESTORE_FAILED" &&
        SplitParents(current).Any(d=>d.Connector==original.Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(d.EdidSha256??"",original.EdidSha256??"") &&
            d.Rotation==original.Rotation && d.Current.Width==original.Current.Width && d.Current.Height==original.Current.Height);

    async Task<DesktopReply> BeginDirectionTrial(BoxClient client,DesktopCommand command,CancellationToken cancellation)
    {
        var address=client.Address.ToString();
        var status=await ReadInventory(client,cancellation);
        if(status.Config?.Epoch!=command.Epoch || status.Config?.Revision!=command.Revision || status.DisplayGeneration!=command.Generation)
            throw new BoxRequestException("CONFIG_CHANGED");
        var display=SplitParents(status).SingleOrDefault(item=>item.Connector==command.Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(item.EdidSha256??"",command.Edid??""))??throw new BoxRequestException("DISPLAY_CHANGED");
        bool Target(string connector)=>connector==display.Connector || connector.StartsWith(display.Connector+"~",StringComparison.Ordinal);
        if(status.HostDisplay=="off" || status.Outputs?.Any(item=>(item.Occupied||item.State=="in_use")&&Target(item.Connector))==true)
            throw new BoxRequestException("LAYOUT_IN_USE");
        var controller=_outputControllers[address];
        var active=controller.LivePreferences;
        var targets=active?.Eligible(status)??[];
        var reconnect=targets.Any(item=>Target(item.Connector));
        if(reconnect)
        {
            if(command.Value!=true || targets.Any(item=>!Target(item.Connector)))throw new BoxRequestException("LAYOUT_IN_USE");
            if(active!.RequestedSplit(status) is {} split && command.Number is {} angle)
            {
                var delta=angle-display.Rotation;
                var rotatedMode=delta%180==0?display.Current:new Mode(display.Current.Height,display.Current.Width,display.Current.Rate);
                if(split.Rotate(delta).Calculate(rotatedMode).Any(item=>item.Selected &&
                    (!item.ModeSupported || Math.Max(item.Width,item.Height)>Math.Max(status.SplitWidthLimit,status.SplitHeightLimit) ||
                     Math.Min(item.Width,item.Height)>Math.Min(status.SplitWidthLimit,status.SplitHeightLimit))))
                    throw new BoxRequestException("MODE_UNSUPPORTED");
            }
            await client.Stop(cancellation);
            await controller.StopAsync();
            await ReleaseReceiverLease(client);
        }
        try
        {
            var latest=await ReadInventory(client,cancellation);
            var trial=await client.TryDirection(command with {Generation=latest.DisplayGeneration},cancellation);
            _pendingRotations[client]=new(trial.TrialId,status,display,command.Number??display.Rotation,reconnect?active:null);
            return new DesktopReply(Trial:trial);
        }
        catch
        {
            if(reconnect)
            {
                if(active is not null)_pendingRotationResumes[address]=active;
                _resumePending.Add(address);
            }
            throw;
        }
    }

    internal static OutputSelection[] MapLayoutSelection(OutputSelection[] selected,LayoutChange change,DisplayInfo[] targets)
    {
        bool Affected(OutputSelection item)=>item.Connector==change.Connector || item.Connector.StartsWith(change.Connector+"~",StringComparison.Ordinal);
        var old=selected.Where(Affected).ToArray();
        var retained=selected.Where(item=>!Affected(item));
        if(old.Length==0)return retained.ToArray();
        var matches=targets.Where(d=>old.Any(s=>s.Connector==change.Connector || s.RegionId!=null && s.RegionId==d.RegionId || d.Connector==change.Connector));
        return retained.Concat(matches.Select(OutputSelection.From)).Distinct().ToArray();
    }

    readonly HashSet<string> _handledLayoutChanges=new(StringComparer.Ordinal);
    async Task<DesktopReply> ResumeChangedPanel(BoxClient client,DesktopCommand command,CancellationToken cancellation)
    {
        var address=client.Address.ToString();var controller=_outputControllers[address];
        var latest=await ReadInventory(client,cancellation);
        var change=latest.Config?.Changes?.SingleOrDefault(item=>item.Id==command.RowKey && item.Connector==command.Connector &&
            item.State=="applied" && item.Participant && item.Voted);
        var panelLayout=latest.Config?.Layouts?.FirstOrDefault(l=>l.Plan.Connector==command.Connector);
        var panelMatches=change is not null && (change.Plan is null ? panelLayout is null : panelLayout is not null && panelLayout.Revision==change.Revision);
        if(change==null||latest.DeviceId!=command.DeviceId||latest.Config!.Epoch!=command.Epoch||!panelMatches)
            throw new BoxRequestException("CONFIG_CHANGED");
        if(_handledLayoutChanges.Contains(change.Id))return ReadDesktopDashboard();
        var live=controller.LivePreferences;
        if(live is null)
        {
            if((change.Resume?.Length??0)==0)
            {
                _handledLayoutChanges.Add(change.Id);
                return ReadDesktopDashboard();
            }
            live=SafeReadPreferences(client);
        }
        bool Affected(string connector)=>connector==change.Connector||connector.StartsWith(change.Connector+"~",StringComparison.Ordinal);
        var released=_releasedRegions.GetValueOrDefault(address);
        var allTargets=latest.SelectableDisplays.Where(item=>Affected(item.Connector)&&(change.Resume??[]).Contains(item.Connector)).ToArray();
        var targets=allTargets.Where(item=>string.IsNullOrEmpty(item.RegionId)||released?.Contains(item.RegionId)!=true).ToArray();
        var prefs=_preferences.Read(client);
        // A temporarily released but still valid region remains in the default
        // plan. It must not be reconnected as a side effect of a ratio edit.
        var savedTargets=latest.SelectableDisplays.Where(d=>Affected(d.Connector) &&
            (allTargets.Contains(d) || d.RegionId!=null && (prefs.Selected??[]).Any(s=>s.RegionId==d.RegionId))).ToArray();
        var saved=MapLayoutSelection(prefs.Selected??[],change,savedTargets);
        var remaining=(live.Selected??[]).Where(s=>!Affected(s.Connector)).ToArray();
        var active=live with {Selected=remaining,UseSplit=false,ActiveSplitPlan=null};
        client.ForgetChangedRegions(change.Connector);
        await controller.DetachChangedPanel(change.Connector,active);
        try
        {
            _preferences.Save(client,prefs with {Selected=saved,UseSplit=false,ActiveSplitPlan=null});
            if(_drafts.TryGetValue(client.Fingerprint,out var draft))
            {
                var updatedDraft=MapLayoutSelection(draft,change,savedTargets);
                if(updatedDraft.ToHashSet().SetEquals(saved))_drafts.Remove(client.Fingerprint);
                else _drafts[client.Fingerprint]=updatedDraft;
            }
            _temporaryRegions.GetValueOrDefault(address)?.RemoveWhere(s=>Affected(s.Connector));
            foreach(var item in targets.Select(OutputSelection.From).Where(s=>s.RegionId!=null&&!saved.Contains(s)))
            {
                if(!_temporaryRegions.TryGetValue(address,out var temporary))_temporaryRegions[address]=temporary=[];
                temporary.Add(item);
            }
            if(allTargets.Length!=(change.Resume?.Length??0))throw new BoxRequestException("DISPLAY_CHANGED");
            if(targets.Length>0)
            {
                var desired=active with {Selected=remaining.Concat(targets.Select(OutputSelection.From)).ToArray()};
                if(_receiverInfo.TryGetValue(address,out var info) && info.ExclusiveSession && client.HasLease)
                    await client.SwitchLayoutLease(SelectedLayout=="extend" && VideoPort!=0 && info.OutputStreaming &&
                        UseSharedLease(info,latest),cancellation);
                try { await ResumeReceiverStreams(client,desired,cancellation); }
                catch (DisplayPreparationRequiredException)
                {
                    _pendingRotationResumes.Remove(address);
                    _resumePending.Remove(address);
                    SetStatus(()=>Text("接收端布局已应用。Windows 虚拟屏需要添加所选显示模式，请点击「连接」按提示授权添加。",
                        "Receiver layout applied. Select Connect to authorize adding the required display mode."));
                }
            }
            _handledLayoutChanges.Add(change.Id);
        }
        finally
        {
            if(controller.ActiveOutputs().Count==0 && remaining.Length==0 && _handledLayoutChanges.Contains(change.Id))
            {
                await controller.StopAsync();await ReleaseReceiverLease(client);
            }
            else _reservations.Trim();
            UpdateOutputList();
        }
        return ReadDesktopDashboard();
    }

    async Task ResumeReceiverStreams(BoxClient client,ReceiverPreferences preferences,CancellationToken cancellation,DesktopCommand? interactive=null)
    {
        var address=client.Address.ToString();
        var latest=await ReadInventory(client,cancellation);
        var info=_receiverInfo[address];
        if(preferences.Eligible(latest).Length==0)throw new BoxRequestException("DISPLAY_CHANGED");
        Task Start() => ConnectOutputs(client,latest,preferences,info.ExactOutputModes,cancellation);
        if(interactive is { Action: "region-connect" })
        {
            if(latest.DisplayGeneration!=interactive.Generation)throw new BoxRequestException("DISPLAY_CHANGED");
            await ConnectWithPreparation(client,latest,info,preferences,interactive.ConfirmElevation,cancellation,Start);
        }
        else await WithReceiverLease(client,info,cancellation,Start,shared:UseSharedLease(info,latest));
        await ReadInventory(client,cancellation);
    }

    async Task<DesktopReply> ChangeRegionConnection(DesktopCommand command,CancellationToken cancellation)
    {
        var client=RequireDesktopReceiver(command);
        var address=client.Address.ToString();
        var status=await ReadInventory(client,cancellation);
        var region=status.Published?.SingleOrDefault(item=>item.Connector==command.Connector && item.RegionId==command.RowKey && item.RegionId!=null)
            ??throw new BoxRequestException("DISPLAY_CHANGED");
        if(status.DisplayGeneration!=command.Generation)throw new BoxRequestException("DISPLAY_CHANGED");
        var controller=_outputControllers[address];
        if(command.Action=="region-release")
        {
            await controller.ReleaseRegion(client,region,cancellation);
            if(!_releasedRegions.TryGetValue(address,out var released))_releasedRegions[address]=released=new(StringComparer.Ordinal);
            if(SafeReadPreferences(client).Selected?.Contains(OutputSelection.From(region))==true)released.Add(region.RegionId!);
            _temporaryRegions.GetValueOrDefault(address)?.Remove(OutputSelection.From(region));
            if(!controller.Requested){_resumePending.Remove(address);await ReleaseReceiverLease(client);}
        }
        else
        {
            if(status.Outputs?.Any(item=>item.Connector==region.Connector && item.Occupied)==true)throw new BoxRequestException("OUTPUT_IN_USE");
            var preferences=controller.LivePreferences??SafeReadPreferences(client) with {Selected=[]};
            var active=preferences.Eligible(status).Select(OutputSelection.From).Append(OutputSelection.From(region)).Distinct().ToArray();
            await ResumeReceiverStreams(client,preferences with {Selected=active,UseSplit=false,ActiveSplitPlan=null},cancellation,command);
            _releasedRegions.GetValueOrDefault(address)?.Remove(region.RegionId!);
            if(SafeReadPreferences(client).Selected?.Contains(OutputSelection.From(region))!=true)
            {
                if(!_temporaryRegions.TryGetValue(address,out var temporary))_temporaryRegions[address]=temporary=[];
                temporary.Add(OutputSelection.From(region));
            }
        }
        await ReadInventory(client,cancellation);
        UpdateOutputList();
        return ReadDesktopDashboard();
    }

    static bool CanSelectDesktopRow(UnifiedDisplayRow row)=>row.Checkable && row.Online && !row.NeedsRepair &&
        !row.Busy && !row.PlaybackBlocked && row.Display is {LinkBad:false};

    void SetVisibleSelections(string[] keys,bool selected)
    {
        var byKey=CollectUnifiedRows(_receiverFilter).ToDictionary(row=>row.RowKey,StringComparer.Ordinal);
        var visible=keys.Distinct(StringComparer.Ordinal).Select(key=>byKey.GetValueOrDefault(key)??throw new BoxRequestException("DISPLAY_CHANGED")).ToArray();
        if(visible.Any(row=>!row.Checkable || selected && !CanSelectDesktopRow(row)))throw new BoxRequestException("DISPLAY_CHANGED");
        foreach(var row in visible.Where(row=>row.Checked!=selected))
            SetUnifiedRowChecked(new UnifiedRowTag(row.Address,row.Fingerprint,row.Selection,row.RowKey,row.Checkable,row.ActionKind),selected,refresh:false);
        UpdateOutputList();
    }
}
