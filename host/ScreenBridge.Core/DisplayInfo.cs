namespace ScreenBridge;

public sealed record Mode(int Width, int Height, double Rate);

public sealed record DisplayInfo(string Connector, int WidthMm, int HeightMm, Mode Current, Mode[]? Modes,
    Mode? Preferred=null, bool Active=false, bool Primary=false, int X=0, int Y=0, string? EdidSha256=null,int Number=0,Mode? Native=null,bool LinkBad=false,bool SharedEdid=false,bool Sleeping=false,string? Parent=null,
    int Rotation=0,string? RegionId=null);

public sealed record PublishedLayout(DisplaySplitPlan Plan,Dictionary<int,string> Ids,long Revision,bool Private=false);
public sealed record ScreenDirection(string Connector,string? Edid,int Angle);
public sealed record ReceiverConfig(string Epoch,long Revision,string Name,PublishedLayout[]? Layouts,ScreenDirection[]? Directions,
    string Cursor,string? Rotating=null,bool CanRotate=false,bool CanShare=false,int MaxGridAxis=DisplaySplitPlan.LegacyAxis,
    int RegionCapacity=0,bool LayoutApproval=false,LayoutChange[]? Changes=null);
public sealed record LayoutChange(string Id,string Connector,string State,DisplaySplitPlan? Plan,bool Private,
    bool Requester,bool Participant,bool Voted,int Remaining,string[]? Resume,string[]? Previous,long Revision,int Seconds,string[]? Choices=null);
internal sealed record RotationTrial(string TrialId,int Seconds,int Angle);
