using System.Globalization;

namespace ScreenBridge;

static class SplitLayoutPresets
{
    internal static readonly (int[] Columns,int[] Rows)[] Sizes =
        [([1],[1]),([1,1],[1]),([1,2],[1]),([2,1],[1]),([1],[1,1]),([1],[1,2]),([1,1,1],[1,1,1])];

    internal static int Identify(DisplaySplitPlan plan)
    {
        if(plan.Slots.Any(slot=>slot.Columns>1||slot.Rows>1))return Sizes.Length;
        var index=Array.FindIndex(Sizes,preset=>Equivalent(plan.ColumnWeights,preset.Columns)&&Equivalent(plan.RowWeights,preset.Rows));
        return index<0?Sizes.Length:index;
    }

    static bool Equivalent(int[] first,int[] second) => first.Length==second.Length &&
        first.Select((weight,index)=>(long)weight*second[0]==(long)second[index]*first[0]).All(equal=>equal);

    internal static int[] FromEdges(int length,int[] edges)
    {
        foreach(var axis in Sizes.SelectMany(preset=>new[]{preset.Columns,preset.Rows}).Where(weights=>weights.Length+1==edges.Length))
            if(DisplaySplitPlan.Edges(length,axis).SequenceEqual(edges))return axis;
        var spans=edges.Zip(edges.Skip(1),(from,to)=>to-from).ToArray();
        return Normalize(spans);
    }

    internal static bool TryParse(string text, int length, out int[] weights)
    {
        weights=[];
        if(text.Length>128)return false;
        var parts=text.Replace('：',':').Split(':',StringSplitOptions.TrimEntries);
        if(parts.Length is <1 or >DisplaySplitPlan.MaxAxis)return false;
        var scaled=new int[parts.Length];
        for(var i=0;i<parts.Length;i++)
        {
            var part=parts[i];
            if(part.EndsWith('.') || !decimal.TryParse(part,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var value)
                || value is <=0 or >32768 || decimal.Round(value,4)!=value)return false;
            scaled[i]=(int)(value*10000);
        }
        weights=Normalize(scaled);
        try { DisplaySplitPlan.Edges(length,weights); }
        catch(ArgumentException) { return false; }
        return true;
    }

    internal static int[] Normalize(int[] weights)
    {
        static int Gcd(int a,int b)
        {
            while(b!=0)(a,b)=(b,a%b);
            return a;
        }
        var divisor=weights.Aggregate(Gcd);
        return divisor==1?weights:weights.Select(weight=>weight/divisor).ToArray();
    }
}
