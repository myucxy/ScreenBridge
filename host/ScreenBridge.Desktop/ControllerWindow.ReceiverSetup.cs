namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    string DisplayName(ReceiverEntry entry)
    {
        var receiver=inventory.GetValueOrDefault(entry.Id);
        if(!string.IsNullOrWhiteSpace(receiver?.Config?.Name))return receiver.Config.Name;
        if(!string.IsNullOrWhiteSpace(receiver?.Model))return receiver.Model;
        return PlatformName(entry.Platform)+" · "+entry.Address.Split('.').Last();
    }
    static int ConfirmedCount(DesktopReceiver receiver) => receiver.Online&&!receiver.Sleeping?receiver.Outputs.Count(item=>item.Confirmed):0;

    async Task ChangeRegionAsync(DesktopDisplayRow row)
    {
        if(operation!=null||windowsSession is not {} session||row.Display?.RegionId is not {} regionId)return;
        var receiver=inventory.Values.FirstOrDefault(item=>item.Address==row.Address&&item.Fingerprint==row.Fingerprint);
        if(receiver is null)return;
        var entry=devices.FirstOrDefault(item=>item.Address==row.Address && item.Fingerprint==row.Fingerprint);
        var targetName=entry is not null?DisplayName(entry):row.Address;
        if(row.Action=="region-release"&&!await ConfirmAsync(T("释放此分区","Release region"),
            T($"释放 {targetName} · {row.DisplayLabel} 供其他电脑连接？本机默认方案和其他画面不变。",$"Release {targetName} · {row.DisplayLabel} for another PC? Other streams and the default plan are unchanged.")))return;
        async Task Change()=>ApplyDashboardReply(await session.SendAsync(new DesktopCommand(row.Action,row.Address,row.Fingerprint,
            Connector:row.Display.Connector,RowKey:regionId,Generation:receiver.Generation)));
        if(row.Action=="region-connect")await RunConnectionAsync(Change);else await RunOperation(Change);
    }

    Task ChangeVisibleAsync(bool check,IEnumerable<DesktopDisplayRow>? subset=null)
    {
        if(windowsSession is not {} session)return Task.CompletedTask;
        var keys=(subset??displayedRows.Values.Select(view=>view.Model)).Where(row=>row.Checkable && row.Checked!=check && (!check || row.Available)).Select(row=>row.Key).ToArray();
        if(keys.Length==0)return Task.CompletedTask;
        return RunOperation(async()=>ApplyDashboardReply(await session.SendAsync(new DesktopCommand(check?"select-available":"clear-selection",RowKeys:keys))));
    }

    async Task DisconnectCurrentAsync()
    {
        if(selected is not {} entry || entry.Address!=receiverFilter || operation is not null)return;
        if(await ConfirmAsync(T("断开此设备","Disconnect device"),T($"断开本机在 {entry.Address} 的所有画面？保留默认方案，其他电脑继续使用。",$"Disconnect this PC’s streams on {entry.Address}? Other PCs and saved selections are unaffected.")))
            await RunOperation(()=>SendDashboardAsync("disconnect",entry.Address,entry.Fingerprint));
    }

    async Task DisconnectAllConfirmedAsync()
    {
        var targets=inventory.Values.Where(item=>item.Requested).Select(item=>item.Address).Distinct().ToArray();
        if(operation is not null || targets.Length==0 || !await ConfirmAsync(T("断开本机全部连接","Disconnect this PC"),
            T("将断开下列设备上本机使用的画面，保留默认方案。","Stop this PC’s streams on the following receivers and keep the default plan.")+"\n"+string.Join(" · ",targets)))return;
        await RunOperation(()=>SendDashboardAsync("disconnect-all"));
    }


    static DesktopCommand ConfigCommand(string action,DesktopReceiver receiver,DisplayInfo? display=null,int? number=null,string? name=null,DisplaySplitPlan? layout=null,string? trial=null)=>
        new(action,receiver.Address,receiver.Fingerprint,DeviceId:receiver.DeviceId,Connector:display?.Connector,Edid:display?.EdidSha256,Plan:layout,Name:name,Number:number,
            Epoch:receiver.Config?.Epoch,Revision:receiver.Config?.Revision,Generation:receiver.Generation,TrialId:trial);


    string AngleLabel(DisplayInfo display,int angle)
    {
        var naturalLandscape=(display.Current.Width>=display.Current.Height) != (display.Rotation%180!=0);
        var direction=naturalLandscape!=(angle%180!=0)?T("横向","Landscape"):T("纵向","Portrait");
        return $"{direction} · {angle}°";
    }

}
