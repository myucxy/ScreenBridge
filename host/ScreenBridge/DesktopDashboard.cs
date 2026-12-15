using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    internal DesktopReply ReadDesktopDashboard()
    {
        var preferences = SnapshotPreferences();
        var removed=new List<string>();
        var added=0;
        var retained=0;
        var selectedPreferences=new List<ReceiverPreferences>();
        var unavailable=new List<string>();
        foreach(var (address,client) in _pairedReceivers)
        {
            var saved=SafeReadPreferences(client,preferences);
            var selection=_drafts.GetValueOrDefault(client.Fingerprint)??saved.Selected??[];
            if(selection.Length>0)selectedPreferences.Add(saved);
            if(!_inventories.TryGetValue(address,out var inventory)||_offlineReceivers.Contains(address)||_repairReasons.ContainsKey(address))continue;
            var chosen=(saved with {Selected=SessionSelection(address,selection)}).Eligible(inventory);
            var names=chosen.Select(display=>display.Connector).ToHashSet(StringComparer.Ordinal);
            var current=_outputControllers[address].ActiveOutputs().Select(output=>output.Connector).ToHashSet(StringComparer.Ordinal);
            added+=names.Except(current).Count(port=>!_outputControllers[address].CanRetry(inventory,port));
            retained+=names.Intersect(current).Count();
            foreach(var port in current.Except(names))
            {
                var display=inventory.SelectableDisplays.Concat(inventory.SplitDisplays??[]).FirstOrDefault(item=>item.Connector==port);
                var label=display is {Parent:not null}?RegionLabel(display,inventory):display is null?port.Split('~')[0]:DisplayLabelFor(display,inventory);
                var name=inventory.Config?.Name is {Length:>0} title?$"{title} ({address})":address;
                removed.Add($"{name} · {label}");
            }
            if(selection.Any(item=>item.RegionId is not null && item.Resolve(inventory.SelectableDisplays) is null))
                unavailable.Add(Text($"{address} 的分区已变化，请重新选择。",$"Regions changed on {address}. Select again."));
            else if(selection.Any(item=>inventory.Outputs?.Any(output=>output.Occupied&&output.Connector==item.Connector)==true))
                unavailable.Add(Text($"{address} 有区域被占用，本次跳过。",$"Occupied regions on {address} will be skipped."));
        }
        var updates=_receiverInfo.Values.Count(info=>info.StagedUpdate is not null||HasNewerReceiverRelease(info));
        var clientUpdate=_pendingClientUpdate is not null||HasNewerClientRelease();
        var hint=unavailable.Count==0?_planHint.Text:string.Join("\n",unavailable);
        var receivers = ReadDesktopReceivers(preferences);
        var byAddress = receivers.ToDictionary(item => item.Address, StringComparer.Ordinal);
        // Project the cover into each snapshot so it clears without replacing an action or error message.
        var message = _status.Text;
        if (_windowsPower.PrivacyCovered && !_windowsPower.Locked && receivers.Any(receiver => receiver.Requested) &&
            !message.Contains(PrivacyCoverMessage, StringComparison.Ordinal))
            message = string.IsNullOrWhiteSpace(message) ? PrivacyCoverMessage : $"{PrivacyCoverMessage}\n{message}";
        return new(Receivers: receivers, Dashboard: new DesktopDashboard(
            CollectUnifiedRows(prefCache: preferences).Select(row => new DesktopDisplayRow(row.RowKey, row.Address, row.Fingerprint, row.PlatformTag,
                row.Display, row.DisplayLabel, row.OutputText, DesktopDisplayDetails(row, byAddress.GetValueOrDefault(row.Address)), row.StatusText,
                $"#{row.StatusColor.R:X2}{row.StatusColor.G:X2}{row.StatusColor.B:X2}", row.ActionText, row.ActionKind,
                row.Checked, row.Checkable, CanSelectDesktopRow(row),
                row.Running, !row.Online || row.NeedsRepair || row.Busy || row.PlaybackBlocked || row.Display?.LinkBad==true || row.ErrorText is not null,RegionOverride(row),row.ScalingHint)).ToArray(),
            _drafts.Count > 0, AnyReceiverActive(), _signIn.Checked, _followPower.Checked, message, SelectedLayout == "mirror",
            _primaryAction.Text, _primaryAction.Enabled, _primaryDisconnect, IsSingleLegacyOrMirrorMode(),
            _profiles.Items.Cast<string>().ToArray(), _profiles.SelectedIndex, _planScreens.Text, hint,
            clientUpdate||updates>0,_planSummary.Text,added,retained,removed.ToArray(),
            selectedPreferences.Select(item=>item.ResumeAtSignIn).Distinct().Count()>1,
            selectedPreferences.Select(item=>item.FollowWindows).Distinct().Count()>1,updates,clientUpdate,
            IsSingleLegacyOrMirrorMode()?_client?.Address.ToString():null, CanMaintainDisplays));
    }

    static string RegionLabel(DisplayInfo display,BoxStatus status)
    {
        var siblings=(display.RegionId is null?status.SplitDisplays:status.Published)?.Where(item=>item.Parent==display.Parent)
            .OrderBy(item=>item.Y).ThenBy(item=>item.X).ToArray()??[];
        var position=Array.FindIndex(siblings,item=>item.Connector==display.Connector)+1;
        var number=position>0?position:display.Number;
        var region=siblings.Length==2 && siblings[0].X==siblings[1].X ? (display.Y==siblings.Min(item=>item.Y)?Text("上区","Top"):Text("下区","Bottom")):
            siblings.Length==2 && siblings[0].Y==siblings[1].Y ? (display.X==siblings.Min(item=>item.X)?Text("左区","Left"):Text("右区","Right")):
            Text($"分区 {number}",$"Region {number}");
        return $"{display.Parent} · {region}";
    }

    string DesktopDisplayDetails(UnifiedDisplayRow row, DesktopReceiver? receiver)
    {
        var details = DesktopDisplayDetails(row);
        if (receiver?.CaptureFor(row.Display?.Connector) is not { } capture) return details;
        var mirror = receiver.CaptureMirror ?? SelectedLayout == "mirror";
        return details + "\n" + capture.Summary(Current == "zh-CN", mirror);
    }

    string DesktopDisplayDetails(UnifiedDisplayRow row)
    {
        if (row.Display is not { } display) return row.OutputTooltip;
        if(display.RegionId is not null && _inventories.TryGetValue(row.Address,out var published))return RegionLabel(display,published);
        var regions=_inventories.GetValueOrDefault(row.Address)?.SplitDisplays?.Where(item=>item.Parent==display.Connector).ToArray()??[];
        if(regions.Length>0)
        {
            var lines=regions.Select(region=>{
                var actual=_outputControllers.GetValueOrDefault(row.Address)?.ReadWindowsMode(region.Connector,useCache:true);
                var label=actual is null?Text("待确认","Pending"):$"{actual.Width} × {actual.Height} · {actual.Rate:0.##} Hz";
                return Text($"分区 {region.Number} · Windows 虚拟屏 {label}",$"Region {region.Number} · Windows virtual display {label}");
            });
            return string.Join('\n',new[] {$"{row.Address} · {row.DisplayLabel}",row.OutputTooltip}.Concat(lines));
        }
        var windowsMode = _outputControllers.GetValueOrDefault(row.Address)?.ReadWindowsMode(display.Connector, useCache: true);
        var windows = windowsMode is { Width: > 0, Height: > 0 }
            ? $"{windowsMode.Width} × {windowsMode.Height} · {windowsMode.Rate:0.##} Hz" : Text("未读取", "Unavailable");
        var output = row.Online && !row.NeedsRepair && OwnsOutput(row.Address, display.Connector)
            ? _inventories.GetValueOrDefault(row.Address)?.Outputs?.FirstOrDefault(item => item.Connector == display.Connector && !item.Occupied && item.State != "in_use")
            : null;
        return string.Join('\n', new[] { $"{row.Address} · {row.DisplayLabel}", row.OutputTooltip,
            $"{Text("实际输出", "Current output")} {row.OutputText.Replace('\n', ' ')}",
            $"{Text("Windows 虚拟屏", "Windows virtual display")} {windows}", output?.Codec, output?.Decoder,
            output?.StreamProfile is { BitrateKbps: > 0 } stream ? FormattableString.Invariant($"{stream.BitrateKbps / 1000.0:0.##} Mbps") : null,
            output is { ConnectMs: > 0 } ? $"{Text("连接耗时", "Connection")} {output.ConnectMs} ms" : null }.Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    async Task<DesktopReply> ExecuteDesktopDashboardCommand(DesktopCommand command, CancellationToken cancellation)
    {
        if(command.Action.StartsWith("config-",StringComparison.Ordinal))return await ChangeReceiverConfiguration(command,cancellation);
        if(command.Action is "region-connect" or "region-release")return await ChangeRegionConnection(command,cancellation);
        if (command.Action.StartsWith("layout-", StringComparison.Ordinal))
            return await ExecuteDesktopLayoutCommand(command, cancellation);
        if (command.Action.StartsWith("settings-", StringComparison.Ordinal))
            return await ExecuteDesktopSettingsCommand(command, cancellation);
        _statusMessage = null;
        _status.Text = "";
        switch (command.Action)
        {
            case "refresh-all":
                await RefreshDesktopInventoryAsync(cancellation);
                break;
            case "focus":
                _receiverFilter = command.Address is null ? null : RequireDesktopReceiver(command).Address.ToString();
                // Changing the primary receiver while polling can redirect the in-flight work.
                _desktopFocusPending = _receiverFilter is not null && _receiverFilter != _client?.Address.ToString();
                if (_busy || !ApplyPendingDesktopFocus()) UpdateOutputList();
                break;
            case "check-display":
                var row = CollectUnifiedRows().SingleOrDefault(item => item.RowKey == command.RowKey &&
                    StringComparer.OrdinalIgnoreCase.Equals(item.Fingerprint, command.Fingerprint) && item.Address == command.Address);
                if (row is not { Checkable: true } || command.Value is null || command.Value==true && !CanSelectDesktopRow(row)) throw new BoxRequestException("DISPLAY_CHANGED");
                SetUnifiedRowChecked(new UnifiedRowTag(row.Address, row.Fingerprint, row.Selection, row.RowKey, row.Checkable, row.ActionKind), command.Value.Value);
                break;
            case "select-available":
                if(command.RowKeys is null)SelectAllAvailableDisplays();else SetVisibleSelections(command.RowKeys,true);
                break;
            case "clear-selection":
                if(command.RowKeys is null)ClearSelectedDisplays();else SetVisibleSelections(command.RowKeys,false);
                break;
            case "save-plan":
                SaveAllDrafts();
                break;
            case "discard-selection":
                _drafts.Clear();UpdateOutputList();break;
            case "stream-profile" when command.Number is { } index && index >= 0 && index < _profiles.Items.Count:
                _profiles.SelectedIndex = index;
                break;
            case "follow-power":
                ApplyUnifiedPreferenceToggle(prefs => prefs with { FollowWindows = command.Value == true }, updateStartup: false);
                break;
            case "resume-at-sign-in":
                ApplyUnifiedPreferenceToggle(prefs => prefs with { ResumeAtSignIn = command.Value == true }, updateStartup: true);
                break;
            case "connect-plan":
                await ApplyUnifiedPlanAsync(cancellation, allowElevation: true, confirmElevation: command.ConfirmElevation);
                break;
            case "connect-device":
            case "retry-output":
                var client=RequireDesktopReceiver(command);
                var address=client.Address.ToString();
                var controller=_outputControllers[address];
                if(!_receiverInfo.TryGetValue(address,out var info))
                {
                    await ReadInventory(client,cancellation);
                    if(!_receiverInfo.TryGetValue(address,out info))throw new BoxRequestException("DISPLAY_CHANGED");
                }
                if(command.Action=="retry-output")
                {
                    if(!controller.Requested || info.ExclusiveSession && !client.HasLease)throw new BoxRequestException("SESSION_EXPIRED");
                    var status=await ReadInventory(client,cancellation);
                    await controller.RetryOutput(client,status,command,cancellation,(needed,modes,paths) =>
                        PrepareConnectDisplays(needed,modes,paths,allowElevation:true,command.ConfirmElevation,cancellation));
                }
                else
                {
                    if(controller.Requested || SelectedLayout!="extend" || !info.OutputStreaming || _drafts.ContainsKey(client.Fingerprint))
                        throw new BoxRequestException("DISPLAY_CHANGED");
                    var preStatus=await ReadInventory(client,cancellation);
                    if(preStatus.PlaybackSupported==false)throw new InvalidOperationException(PlaybackExplanation(preStatus));
                    var saved=SafeReadPreferences(client);
                    saved=saved with{Selected=SessionSelection(saved.Selected??[],null,_temporaryRegions.GetValueOrDefault(address),controller.LivePreferences?.Selected)};
                    if(preStatus.DisplayGeneration!=command.Generation || saved.Selected is not {Length:>0} || saved.Eligible(preStatus).Length==0)
                        throw new BoxRequestException("DISPLAY_CHANGED");
                    await ConnectWithPreparation(client,preStatus,info,saved,command.ConfirmElevation,cancellation,async()=>{
                        var status=await ReadInventory(client,cancellation);
                        if(status.PlaybackSupported==false)throw new InvalidOperationException(PlaybackExplanation(status));
                        if(status.DisplayGeneration!=command.Generation || saved.Selected is not {Length:>0} || saved.Eligible(status).Length==0)
                            throw new BoxRequestException("DISPLAY_CHANGED");
                        await ConnectOutputs(client,status,saved,info.ExactOutputModes,cancellation);
                    });
                    _releasedRegions.Remove(address);
                    _resumePending.Remove(address);
                    _unifiedConnectErrors.Remove(address);
                    if(TryReadPreferences(client,out var latest))_preferences.Save(client,latest with{ResumeRequested=true});
                    SyncStartup();
                }
                await ReadInventory(client,cancellation);
                UpdateOutputList();
                break;
            case "connect-default":
                await ApplyUnifiedPlanAsync(cancellation,allowElevation:true,useDrafts:false,confirmElevation:command.ConfirmElevation);
                break;
            case "disconnect-all":
                await DisconnectAllAsync();
                break;
            case "remove":
                var removedClient=RequireDesktopReceiver(command);
                var endpoint=removedClient.Address.ToString();
                if (_connectCancellation!=null || _receiverInfo.GetValueOrDefault(endpoint)?.Updating == true ||
                    command.DeviceId!=null && KnownReceiverId(endpoint)!=command.DeviceId)
                    throw new BoxRequestException("DISPLAY_CHANGED");
                await RemoveReceiver(endpoint, skipConfirmation: true, localOnly: command.Value == true);
                break;
            case "split-save":
            case "split-apply":
                await SaveDesktopSplit(command, cancellation);
                break;
            default:
                return new DesktopReply(Error: Text("无法识别控制操作。", "Unknown controller operation."));
        }
        return ReadDesktopDashboard();
    }

    async Task SaveDesktopSplit(DesktopCommand command, CancellationToken cancellation)
    {
        var client = RequireDesktopReceiver(command);
        var address = client.Address.ToString();
        var apply = command.Action == "split-apply";
        var baseline=_inventories.GetValueOrDefault(address);
        var status = apply ? await ReadInventory(client, cancellation) : baseline;
        if (status is null || command.DeviceId!=null && status.DeviceId!=command.DeviceId || command.Plan is not { } plan || SplitParents(status).SingleOrDefault(plan.Matches) is not { } display)
            throw new BoxRequestException("DISPLAY_CHANGED");
        if(apply)
        {
            // Earlier desktop hosts sent only the plan. Validate those against the exact pre-refresh snapshot.
            var legacy=command.Generation==null && command.Connector==null && command.Epoch==null && command.Revision==null;
            if((legacy?baseline?.DisplayGeneration:command.Generation)!=status.DisplayGeneration ||
                (legacy?baseline?.Config?.Epoch:command.Epoch)!=status.Config?.Epoch ||
                (legacy?baseline?.Config?.Revision:command.Revision)!=status.Config?.Revision ||
                !legacy && (command.Connector!=display.Connector || !StringComparer.OrdinalIgnoreCase.Equals(command.Edid??"",display.EdidSha256??"")))
                throw new BoxRequestException("DISPLAY_CHANGED");
            if(status.UsesPublishedLayout || status.Config?.Rotating!=null || status.HostDisplay=="off" ||
               status.Outputs?.Any(o=>(o.Connector==display.Connector||o.Connector.StartsWith(display.Connector+"~",StringComparison.Ordinal)) &&
                   (o.Occupied||o.State is "streaming" or "starting" or "video_pairing" or "in_use" or "rendering_unverified"))==true)
                throw new BoxRequestException("LAYOUT_IN_USE");
        }
        var regions = plan.Calculate(display.Current);
        var useSplit = plan.ColumnWeights.Length > 1 || plan.RowWeights.Length > 1;
        if (apply && useSplit)
        {
            if (!status.SplitPlayback) throw new BoxRequestException("PLAYBACK_UNAVAILABLE");
            var preview = await client.PreviewSplit(status.DisplayGeneration, plan, cancellation);
            var selected = preview.Regions.Where(item => item.Selected).ToArray();
            if (!preview.BudgetFits || selected.Length is < 1 or > 2) throw new BoxRequestException("OUTPUT_BUDGET_EXCEEDED");
            if (selected.Any(item => !item.ModeSupported) || !regions.Any(item => item.Selected)) throw new BoxRequestException("MODE_UNSUPPORTED");
        }
        var preferences = _preferences.Read(client);
        var draft=_drafts.GetValueOrDefault(client.Fingerprint);
        var selection=apply?WithLegacyDisplay(preferences.Selected,display,useSplit):null;
        var edited=apply&&draft!=null?WithLegacyDisplay(draft,display,useSplit):null;
        // A draft must not replace the effective split of a pre-ActiveSplitPlan installation.
        if(!apply && preferences.UseSplit && preferences.ActiveSplitPlan==null)
            preferences=preferences with{ActiveSplitPlan=preferences.RequestedSplit(status)};
        var plans = (preferences.SplitPlans ?? []).Where(item => !item.Matches(display)).Append(plan).ToArray();
        preferences = preferences with { SplitPlans = plans };
        if (apply)
            preferences = preferences with { UseSplit = useSplit, ActiveSplitPlan = useSplit ? plan : null, Selected = selection };
        _preferences.Save(client, preferences);
        if(edited!=null)
        {
            if(edited.ToHashSet().SetEquals(selection!))_drafts.Remove(client.Fingerprint);
            else _drafts[client.Fingerprint]=edited;
        }
        UpdateOutputList();
        SetStatus(() => apply ? Text("已应用布局方案，点击连接可启动分区。", "Layout applied. Connect to start the selected regions.") :
            Text("拆分预览方案已保存。", "Split layout plan saved."));
    }

    internal static OutputSelection[] WithLegacyDisplay(OutputSelection[]? selected,DisplayInfo display,bool split)
    {
        var others=(selected??[]).Where(item=>item.Connector!=display.Connector &&
            !item.Connector.StartsWith(display.Connector+"~",StringComparison.Ordinal)).ToArray();
        if(split && others.Length>0)
            throw new InvalidOperationException(Text("该设备还选有其他屏幕。请使用共享分区或先调整选屏。", "Other displays are selected. Publish shared regions or change the selection first."));
        return [..others,OutputSelection.From(display)];
    }
}
