using System.Text.Json.Serialization;

namespace ScreenBridge;

// A saved split is a layout draft. It is independent of the currently connected routes.
public sealed record SplitSlot(int Id, int Column, int Row, int Columns, int Rows, bool Selected = true);
public sealed record DisplaySplitPlan(string Connector, string? Edid, int[] ColumnWeights, int[] RowWeights, SplitSlot[] Slots,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int PlaybackFps = 0)
{
    internal const int MaxAxis = 8;
    internal const int MaxSlots = MaxAxis * MaxAxis;
    internal const int LegacyAxis = 3;

    internal static DisplaySplitPlan Create(DisplayInfo display, int columns, int rows)
    {
        if (columns is < 1 or > MaxAxis || rows is < 1 or > MaxAxis) throw new ArgumentOutOfRangeException();
        // Existing plans use a fixed stride, including 1 and 4 for two stacked screens.
        var stride = columns <= LegacyAxis && rows <= LegacyAxis ? LegacyAxis : columns;
        return new(display.Connector,display.EdidSha256,Enumerable.Repeat(1,columns).ToArray(),
            Enumerable.Repeat(1,rows).ToArray(),
            Enumerable.Range(0,rows).SelectMany(row=>Enumerable.Range(0,columns)
                .Select(column=>new SplitSlot(row*stride+column+1,column,row,1,1))).ToArray());
    }

    internal DisplaySplitPlan WithAxis(DisplayInfo display, bool columns, int[] weights)
    {
        var x=columns?weights:ColumnWeights;
        var y=columns?RowWeights:weights;
        if(x.Length==ColumnWeights.Length && y.Length==RowWeights.Length)
            return this with {ColumnWeights=x,RowWeights=y};
        return Create(display,x.Length,y.Length) with {ColumnWeights=x,RowWeights=y,PlaybackFps=PlaybackFps};
    }

    internal bool FitsGrid(int limit) => ColumnWeights.Length<=limit && RowWeights.Length<=limit;

    internal bool Matches(DisplayInfo display) => Connector==display.Connector &&
        StringComparer.OrdinalIgnoreCase.Equals(Edid??"",display.EdidSha256??"");

    // Same clockwise coordinate transform as receiver/display_orientation.go. Keep slot IDs,
    // selection and frame rate attached to the original region even for merged rectangles.
    internal DisplaySplitPlan Rotate(int delta)
    {
        if(delta%90!=0)throw new ArgumentOutOfRangeException(nameof(delta));
        var result=this;
        for(var turns=(delta%360+360)%360/90;turns>0;turns--)
        {
            var height=result.RowWeights.Length;
            result=result with {
                ColumnWeights=result.RowWeights.Reverse().ToArray(), RowWeights=result.ColumnWeights,
                Slots=result.Slots.Select(slot=>slot with{Column=height-slot.Row-slot.Rows,Row=slot.Column,
                    Columns=slot.Rows,Rows=slot.Columns}).ToArray()
            };
        }
        return result;
    }

    internal bool SameLayout(DisplaySplitPlan other) => PlaybackFps==other.PlaybackFps &&
        ColumnWeights.SequenceEqual(other.ColumnWeights) && RowWeights.SequenceEqual(other.RowWeights) &&
        Slots.OrderBy(slot=>slot.Id).SequenceEqual(other.Slots.OrderBy(slot=>slot.Id));

    internal double RegionRate(double physicalRate) => PlaybackFps == 0 ? physicalRate : Math.Min(physicalRate, PlaybackFps);

    internal static int[] Edges(int length, int[] weights)
    {
        if (length is < 2 or > 32768 || weights is null || weights.Length is < 1 or > MaxAxis ||
            weights.Any(weight=>weight is < 1 or > 32768)) throw new ArgumentException("Invalid split weights or dimensions.");
        var usable = length - length%2;
        long total=weights.Sum(weight=>(long)weight), soFar=0;
        var edges=new int[weights.Length+1];
        edges[^1]=usable;
        for(var i=1;i<weights.Length;i++)
        {
            soFar+=weights[i-1];
            var numerator=usable*soFar;
            var divisor=2*total;
            var units=numerator/divisor;
            if(2*(numerator%divisor)>divisor)units++;
            edges[i]=(int)(2*units);
        }
        if(edges.Zip(edges.Skip(1)).Any(pair=>pair.First>=pair.Second))
            throw new ArgumentException("Split contains an empty region.");
        return edges;
    }

    internal SplitRegion[] Calculate(Mode mode)
    {
        if (PlaybackFps is not (0 or 30 or 45 or 60)) throw new ArgumentException("Invalid split playback rate.");
        var x=Edges(mode.Width,ColumnWeights);
        var y=Edges(mode.Height,RowWeights);
        if(Slots is null || Slots.Length is < 1 or > MaxSlots)throw new ArgumentException("Invalid split slots.");
        var occupied=new bool[RowWeights.Length,ColumnWeights.Length];
        var ids=new HashSet<int>();
        var regions=new List<SplitRegion>();
        foreach(var slot in Slots)
        {
            if(slot is null || slot.Id is < 1 or > MaxSlots || !ids.Add(slot.Id) || slot.Column<0 || slot.Row<0 ||
                slot.Columns<1 || slot.Rows<1 || slot.Column>=ColumnWeights.Length || slot.Row>=RowWeights.Length ||
                slot.Columns>ColumnWeights.Length-slot.Column || slot.Rows>RowWeights.Length-slot.Row)
                throw new ArgumentException("Invalid split slot.");
            for(var row=slot.Row;row<slot.Row+slot.Rows;row++)
                for(var col=slot.Column;col<slot.Column+slot.Columns;col++)
                {
                    if(occupied[row,col])throw new ArgumentException("Split slots overlap.");
                    occupied[row,col]=true;
                }
            var left=x[slot.Column];
            var top=y[slot.Row];
            var width=x[slot.Column+slot.Columns]-left;
            var height=y[slot.Row+slot.Rows]-top;
            var valid=IsSupportedMode(width,height,RegionRate(mode.Rate));
            regions.Add(new(slot.Id,left,top,width,height,slot.Selected,valid));
        }
        if(occupied.Cast<bool>().Any(cell=>!cell))throw new ArgumentException("Split slots must cover the grid.");
        return regions.OrderBy(r=>r.Id).ToArray();
    }

    internal static bool IsSupportedMode(int width,int height,double rate)
    {
        var fps=(int)Math.Round(rate,MidpointRounding.AwayFromZero);
        if(fps==59&&Math.Abs(rate-59)<=.2)fps=60;
        var longSide=Math.Max(width,height);
        var shortSide=Math.Min(width,height);
        return width>=640 && height>=480 && longSide<=3840 && shortSide<=2160 &&
            width%2==0&&height%2==0&&fps is >=24 and <=75;
    }

    internal DisplaySplitPlan Merge(IEnumerable<int> selectedIds)
    {
        var selected=selectedIds.ToHashSet();
        var slots=Slots.Where(slot=>selected.Contains(slot.Id)).ToArray();
        if(slots.Length<2||slots.Length!=selected.Count)throw new ArgumentException("Select at least two existing regions.");
        var left=slots.Min(s=>s.Column);var top=slots.Min(s=>s.Row);
        var right=slots.Max(s=>s.Column+s.Columns);var bottom=slots.Max(s=>s.Row+s.Rows);
        if(slots.Sum(s=>s.Columns*s.Rows)!=(right-left)*(bottom-top))throw new ArgumentException("Merge must form a rectangle.");
        var first=slots.OrderBy(s=>s.Row).ThenBy(s=>s.Column).First();
        return this with {Slots=Slots.Where(s=>!selected.Contains(s.Id)).Append(
            new(first.Id,left,top,right-left,bottom-top,slots.Any(s=>s.Selected))).OrderBy(s=>s.Id).ToArray()};
    }

    internal DisplaySplitPlan Split(int id)
    {
        var region=Slots.Single(s=>s.Id==id);
        if(region.Columns==1&&region.Rows==1)return this;
        var occupied=Slots.Where(s=>s.Id!=id).Select(s=>s.Id).ToHashSet();
        occupied.Add(id);
        var parts=new List<SplitSlot>();
        for(var row=region.Row;row<region.Row+region.Rows;row++)
            for(var col=region.Column;col<region.Column+region.Columns;col++)
            {
                var next=parts.Count==0?id:Enumerable.Range(1,MaxSlots).First(candidate=>!occupied.Contains(candidate));
                occupied.Add(next);
                parts.Add(new(next,col,row,1,1,region.Selected));
            }
        return this with { Slots=Slots.Where(s=>s.Id!=id).Concat(parts).OrderBy(s=>s.Id).ToArray() };
    }

    internal static int MinimumBitrate(IEnumerable<SplitRegion> regions)=>regions.Count(region=>region.Selected)*8000;
}

sealed record SplitRegion(int Id,int X,int Y,int Width,int Height,bool Selected,bool ModeSupported)
{
    internal bool Contains(double x, double y) => x>=X && x<X+Width && y>=Y && y<Y+Height;
}

sealed record SplitPreview(long DisplayGeneration, int ParentWidth, int ParentHeight, double RefreshRate,
    SplitRegion[] Regions, int MinimumBitrateKbps, int BudgetKbps, bool BudgetFits);
