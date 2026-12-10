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

sealed class SplitLayoutCanvas : Control
{
    Mode? _mode;
    SplitRegion[] _regions=[];
    int[] _columns=[],_rows=[];
    HashSet<int> _focused=[];
    Divider? _hovered,_dragging;
    int _lastDragPixel;
    float _dragOffset;
    RectangleF _dragViewport;
    readonly record struct Divider(bool Columns,int Index);

    internal event Action<bool,int[]>? WeightsChanged;
    internal event Action<int,bool>? RegionClicked;

    internal SplitLayoutCanvas()
    {
        AccessibleName=TextForPreview;
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);
    }

    static string TextForPreview=>UiLanguage.Text("可拖动的分区预览","Draggable display preview");

    internal void SetLayout(Mode mode,DisplaySplitPlan plan,SplitRegion[] regions)
    {
        _mode=mode;
        _regions=regions;
        _columns=DisplaySplitPlan.Edges(mode.Width,plan.ColumnWeights);
        _rows=DisplaySplitPlan.Edges(mode.Height,plan.RowWeights);
        Invalidate();
    }

    internal void FocusRegions(IEnumerable<int> ids)
    {
        var next=ids.ToHashSet();
        if(_focused.SetEquals(next))return;
        _focused=next;
        Invalidate();
    }

    internal RectangleF Viewport()
    {
        if(_mode is not { } mode)return RectangleF.Empty;
        var pad=LogicalToDeviceUnits(14);
        var scale=Math.Min((ClientSize.Width-2f*pad)/mode.Width,(ClientSize.Height-2f*pad)/mode.Height);
        if(scale<=0)return RectangleF.Empty;
        return new((ClientSize.Width-mode.Width*scale)/2,(ClientSize.Height-mode.Height*scale)/2,mode.Width*scale,mode.Height*scale);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if(_mode is not { } mode)return;
        var box=Viewport();
        if(box.IsEmpty)return;
        var highContrast=SystemInformation.HighContrast;
        var edge=highContrast?SystemColors.WindowText:ScreenBridgeTheme.Border;
        var accent=highContrast?SystemColors.Highlight:ScreenBridgeTheme.Accent;
        var scale=box.Width/mode.Width;
        using var panel=new SolidBrush(highContrast?SystemColors.Window:ScreenBridgeTheme.Background);
        RoundedGeometry.Paint(e.Graphics,ClientRectangle,LogicalToDeviceUnits(8),panel,edge,WindowChrome.DpiStroke(DeviceDpi));
        foreach(var region in _regions)
        {
            var bounds=new RectangleF(box.X+region.X*scale,box.Y+region.Y*scale,region.Width*scale,region.Height*scale);
            var focused=_focused.Contains(region.Id);
            var color=highContrast?(focused?SystemColors.Highlight:SystemColors.Window):
                region.Selected?(region.ModeSupported?ScreenBridgeTheme.SelectedSurface:ScreenBridgeTheme.DangerSurface):ScreenBridgeTheme.Panel;
            using var fill=new SolidBrush(color);
            e.Graphics.FillRectangle(fill,bounds);
            using var border=new Pen(edge);
            e.Graphics.DrawRectangle(border,bounds.X,bounds.Y,bounds.Width,bounds.Height);
            if(focused&&bounds.Width>4&&bounds.Height>4)
            {
                var outline=Rectangle.Round(bounds);
                outline.Inflate(-2,-2);
                using var clear=new SolidBrush(Color.Transparent);
                RoundedGeometry.Paint(e.Graphics,outline,LogicalToDeviceUnits(4),clear,accent,WindowChrome.DpiStroke(DeviceDpi));
            }
            var textBounds=Rectangle.Round(bounds);
            if(textBounds.Width<12||textBounds.Height<12)continue;
            var size=$"{region.Width} × {region.Height}";
            var showSize=textBounds.Height>=Font.Height*2+4&&textBounds.Width>=TextRenderer.MeasureText(size,Font).Width+4;
            var label=showSize?$"{region.Id}\n{size}":region.Id.ToString();
            var ink=highContrast?(focused?SystemColors.HighlightText:SystemColors.WindowText):
                region.Selected?ScreenBridgeTheme.Ink:ScreenBridgeTheme.Muted;
            TextRenderer.DrawText(e.Graphics,label,Font,textBounds,ink,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix);
        }
        if((_dragging??_hovered) is { } divider)PaintDivider(e.Graphics,box,scale,divider,accent);
    }

    void PaintDivider(Graphics graphics,RectangleF box,float scale,Divider divider,Color accent)
    {
        var pixel=(divider.Columns?_columns:_rows)[divider.Index];
        using var pen=new Pen(accent,LogicalToDeviceUnits(2));
        foreach(var region in _regions)
        {
            if(divider.Columns && region.X==pixel)
                graphics.DrawLine(pen,box.X+pixel*scale,box.Y+region.Y*scale,box.X+pixel*scale,box.Y+(region.Y+region.Height)*scale);
            if(!divider.Columns && region.Y==pixel)
                graphics.DrawLine(pen,box.X+region.X*scale,box.Y+pixel*scale,box.X+(region.X+region.Width)*scale,box.Y+pixel*scale);
        }
    }

    (float X,float Y) PhysicalPoint(Point location,RectangleF viewport)
    {
        var scale=viewport.Width/_mode!.Width;
        return ((location.X-viewport.X)/scale,(location.Y-viewport.Y)/scale);
    }

    Divider? HitDivider(Point location,RectangleF viewport)
    {
        if(viewport.IsEmpty||!viewport.Contains(location))return null;
        var (x,y)=PhysicalPoint(location,viewport);
        var tolerance=LogicalToDeviceUnits(7)*_mode!.Width/viewport.Width;
        Divider? best=null;
        var distance=tolerance;
        for(var column=1;column<_columns.Length-1;column++)
        {
            var edge=_columns[column];
            var delta=Math.Abs(x-edge);
            if(delta<distance&&_regions.Any(region=>region.X==edge&&y>=region.Y&&y<=region.Y+region.Height))
            {
                distance=delta;
                best=new(true,column);
            }
        }
        for(var row=1;row<_rows.Length-1;row++)
        {
            var edge=_rows[row];
            var delta=Math.Abs(y-edge);
            if(delta<distance&&_regions.Any(region=>region.Y==edge&&x>=region.X&&x<=region.X+region.Width))
            {
                distance=delta;
                best=new(false,row);
            }
        }
        return best;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left)return;
        var viewport=Viewport();
        if(!viewport.Contains(e.Location))return;
        var (x,y)=PhysicalPoint(e.Location,viewport);
        if(HitDivider(e.Location,viewport) is { } divider)
        {
            _dragging=divider;
            _dragViewport=viewport;
            _lastDragPixel=(divider.Columns?_columns:_rows)[divider.Index];
            _dragOffset=_lastDragPixel-(divider.Columns?x:y);
            Capture=true;
            Invalidate();
            return;
        }
        if(_regions.FirstOrDefault(region=>region.Bounds.Contains((int)x,(int)y)) is { } hit)
            RegionClicked?.Invoke(hit.Id,ModifierKeys.HasFlag(Keys.Control));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(_dragging is not { } divider||!Capture||_mode is not { } mode)
        {
            UpdateHover(HitDivider(e.Location,Viewport()));
            return;
        }
        var (x,y)=PhysicalPoint(e.Location,_dragViewport);
        var edges=(int[])(divider.Columns?_columns:_rows).Clone();
        var low=edges[divider.Index-1]+2;
        var high=edges[divider.Index+1]-2;
        if(high<low)return;
        var pixel=Math.Clamp(2*(int)Math.Round(((divider.Columns?x:y)+_dragOffset)/2),low,high);
        if(pixel==_lastDragPixel)return;
        edges[divider.Index]=_lastDragPixel=pixel;
        var weights=SplitLayoutPresets.FromEdges(divider.Columns?mode.Width:mode.Height,edges);
        WeightsChanged?.Invoke(divider.Columns,weights);
    }

    void UpdateHover(Divider? divider)
    {
        if(_hovered==divider)return;
        _hovered=divider;
        Cursor=divider is { } hit ? hit.Columns?Cursors.VSplit:Cursors.HSplit : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button!=MouseButtons.Left||_dragging is null)return;
        Capture=false;
        UpdateHover(HitDivider(e.Location,Viewport()));
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if(Capture)return;
        _dragging=null;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if(_dragging is null)UpdateHover(null);
    }
}
