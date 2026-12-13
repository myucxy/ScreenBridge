using System.Text.Json;

namespace ScreenBridge;

public sealed partial class BoxClient
{
    sealed record RegionTarget(string Connector,string RegionId,string ClaimId);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,RegionTarget> _regionClaims=new(StringComparer.Ordinal);
    string? ClaimId(string connector)=>_regionClaims.GetValueOrDefault(connector)?.ClaimId;

    (string,string)[] StopHeaders(string connector,bool cover)
    {
        var headers=new List<(string,string)>();
        if(cover)headers.Add(("X-ScreenBridge-Keep-Cover","1"));
        if(ClaimId(connector) is {} id)headers.Add(("X-ScreenBridge-Claim",id));
        return headers.ToArray();
    }

    internal async Task ClaimRegions(BoxStatus status, DisplayInfo[] targets,CancellationToken cancellation)
    {
        if(status.Config is not {} config || !targets.Any(item=>item.RegionId is not null))return;
        var newlyCreated=new List<RegionTarget>();
        var requested=targets.Where(item=>item.RegionId is not null).Select(item=>{
            if(_regionClaims.TryGetValue(item.Connector,out var existing)&&existing.RegionId==item.RegionId)return existing;
            var created=new RegionTarget(item.Connector,item.RegionId!,Guid.NewGuid().ToString("N"));
            newlyCreated.Add(created);
            return created;
        }).ToArray();
        if(requested.All(item=>ClaimId(item.Connector)==item.ClaimId && status.Outputs?.Any(output=>!output.Occupied && output.Connector==item.Connector && output.State is "streaming" or "rendering_unverified")==true))return;
        // Persist stable pending claim IDs before sending so a lost reply can retry or release idempotently.
        foreach(var region in newlyCreated)_regionClaims[region.Connector]=region;
        try
        {
            await Send<BoxStatus>(HttpMethod.Post,"/v5/regions/claim",new {config.Epoch,status.DisplayGeneration,regions=requested},cancellation);
        }
        catch(BoxRequestException)
        {
            foreach(var region in newlyCreated)_regionClaims.TryRemove(new KeyValuePair<string,RegionTarget>(region.Connector,region));
            throw;
        }
    }

    internal async Task ReleaseUnusedRegions(IEnumerable<string> retained,CancellationToken cancellation)
    {
        var keep=retained.ToHashSet(StringComparer.Ordinal);
        var removed=_regionClaims.Values.Where(item=>!keep.Contains(item.Connector)).ToArray();
        if(removed.Length==0)return;
        await Send<BoxStatus>(HttpMethod.Post,"/v5/regions/release",new {regions=removed},cancellation);
        foreach(var region in removed)_regionClaims.TryRemove(new KeyValuePair<string,RegionTarget>(region.Connector,region));
    }

    internal string[] CurrentClaims()=>_regionClaims.Keys.ToArray();

    internal void ForgetChangedRegions(string parent)
    {
        foreach(var key in _regionClaims.Keys.Where(k=>k.StartsWith(parent+"~",StringComparison.Ordinal)))
            _regionClaims.TryRemove(key,out _);
    }

    internal Task<BoxStatus> LayoutDecision(DesktopCommand edit,CancellationToken cancellation)=>
        Send<BoxStatus>(HttpMethod.Post,"/v5/layout/change",new {edit.Epoch,edit.Revision,display_generation=edit.Generation??0,
            connector=edit.Connector,edid=edit.Edid??"",decision=edit.Action["config-".Length..],change_id=edit.RowKey,
            plan=edit.Plan is {} plan?plan with {Edid=plan.Edid??""}:null,clear=edit.Action=="config-request" && edit.Plan==null,
            resume=edit.RowKeys,@private=edit.Action=="config-request" && edit.Value==true},cancellation);

    internal Task<BoxStatus> EditReceiver(DesktopCommand edit,CancellationToken cancellation)=>
        Send<BoxStatus>(HttpMethod.Patch,"/v5/config",new { edit.Epoch,edit.Revision,edit.Name,idle_seconds=edit.Number,
            display_generation=edit.Generation??0,connector=edit.Connector??"",edid=edit.Edid??"",
            plan=edit.Plan is {} plan?plan with { Edid=plan.Edid??"" }:null,clear=edit.Action=="config-clear",@private=edit.Action=="config-private"},cancellation);

    internal Task<RotationTrial> TryDirection(DesktopCommand edit,CancellationToken cancellation)=>
        Send<RotationTrial>(HttpMethod.Post,"/v5/screens/trial",new {edit.Epoch,edit.Revision,display_generation=edit.Generation,
            edit.Connector,edid=edit.Edid??"",angle=edit.Number},cancellation);

    internal Task<BoxStatus> FinishDirection(string id,bool confirm,CancellationToken cancellation)=>
        Send<BoxStatus>(HttpMethod.Post,confirm?"/v5/screens/confirm":"/v5/screens/revert",new {trial_id=id},cancellation);

    internal async Task<BoxStatus?> WatchConfiguration(string cursor,CancellationToken cancellation)
    {
        var reply=await Send<JsonElement>(HttpMethod.Get,"/v5/changes?after="+Uri.EscapeDataString(cursor),cancellation:cancellation,timeout:TimeSpan.FromSeconds(18)).ConfigureAwait(false);
        return reply.TryGetProperty("config",out _)?reply.Deserialize<BoxStatus>(Json):null;
    }
}
