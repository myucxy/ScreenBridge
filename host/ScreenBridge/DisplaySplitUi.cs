namespace ScreenBridge;

sealed partial class MainWindow
{
    static DisplayInfo[] SplitParents(BoxStatus status) =>
        (status.Displays is {Length:>0}?status.Displays:[status.Display]).Where(display=>display is not null&&display.Active&&
            !display.LinkBad&&display.Current.Width>0&&display.Current.Height>0).ToArray();

    bool CanPlanSplit(string address) =>
        _pairedReceivers.ContainsKey(address)&&!_repairReasons.ContainsKey(address)&&
        _inventories.GetValueOrDefault(address) is { } status&&SplitParents(status).Length>0;

    Task ShowSplitLayout(string address)
    {
        if(!_pairedReceivers.TryGetValue(address,out var client)||!CanPlanSplit(address))return Task.CompletedTask;
        var status=_inventories[address];
        var displays=SplitParents(status);
        if(displays.Length==0)return Task.CompletedTask;
        var info=_receiverInfo.GetValueOrDefault(address);
        var remotePreview=info?.SplitDisplayPreview==true&&!_offlineReceivers.Contains(address);
        var budget=status.SplitBudgetKbps>0?status.SplitBudgetKbps:
            info?.Hardware?.MaxBitrateKbps??(info?.Platform=="android"?20000:info?.Platform=="windows"?0:32000);
        var previous=_preferences.Read(client);
        using var dialog=new DisplaySplitDialog(address,displays,previous.SplitPlans??[],budget,remotePreview,async plan=>
        {
            if(!remotePreview)return null;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            return await client.PreviewSplit(status.DisplayGeneration,plan,timeout.Token);
        },_baseFont??Font,BrandIcon,canApply:status.SplitPlayback&&!_offlineReceivers.Contains(address),
            splitWidth:status.SplitWidthLimit,splitHeight:status.SplitHeightLimit,
            maxGridAxis:status.Config?.MaxGridAxis??DisplaySplitPlan.LegacyAxis);
        if(dialog.ShowDialog(this)!=DialogResult.OK)return Task.CompletedTask;
        if(!_pairedReceivers.TryGetValue(address,out var actual)||actual.Fingerprint!=client.Fingerprint)return Task.CompletedTask;
        var updated=_preferences.Read(client) with {SplitPlans=dialog.Plans};
        if(dialog.AppliedPlan is { } selected)
        {
            var parent=displays.First(selected.Matches);
            var useSplit=selected.ColumnWeights.Length>1||selected.RowWeights.Length>1;
            updated=updated with {UseSplit=useSplit,ActiveSplitPlan=useSplit?selected:null,Selected=[OutputSelection.From(parent)]};
            _drafts.Remove(client.Fingerprint);
        }
        _preferences.Save(client,updated);
        SetStatus(()=>dialog.AppliedPlan is not null?UiLanguage.Text("已应用布局方案，点击连接可启动分区。","Layout applied. Connect to start the selected regions."):
            UiLanguage.Text("拆分预览方案已保存。","Split layout plan saved."));
        UpdateOutputList();
        return Task.CompletedTask;
    }
}
