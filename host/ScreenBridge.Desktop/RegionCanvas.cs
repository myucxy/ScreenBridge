using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed class RegionCanvas : Control
{
    static readonly IBrush BackgroundBrush = Brush.Parse("#0A1425");
    static readonly IBrush SelectedBrush = Brush.Parse("#143444");
    static readonly IBrush SelectedAlt = Brush.Parse("#1D3858"),HandleBrush=Brush.Parse("#76EAD4");
    IReadOnlyDictionary<int,string>? names;
    static readonly IBrush IdleBrush = Brush.Parse("#101E32");
    static readonly IBrush WarningBrush = Brush.Parse("#38212D");
    static readonly IBrush Ink = Brush.Parse("#EEF5FF");
    static readonly IPen EdgePen = new Pen(Brush.Parse("#426784"));
    static readonly IPen ActivePen = new Pen(Brush.Parse("#76EAD4"), 2);
    static readonly Cursor ColumnCursor = new(StandardCursorType.SizeWestEast);
    static readonly Cursor RowCursor = new(StandardCursorType.SizeNorthSouth);
    readonly Dictionary<int, (string Text, FormattedText Layout)> labels = [];
    Mode? mode;
    int maxRegionWidth = 3840, maxRegionHeight = 2160;
    int[] columns = [], rows = [];
    SplitRegion[] regions = [];
    IReadOnlySet<int> highlighted = new HashSet<int>();
    Divider? hovered;
    Drag? drag;
    (bool Columns,int[] Weights)? pendingRatio;
    bool framePending;

    readonly record struct Divider(bool Columns, int Index);
    sealed record Drag(Divider Divider, Rect View, double Offset, IPointer Pointer);

    internal event Action<bool, int[]>? RatioDragged;
    internal event Action<int, bool>? RegionClicked;
    internal event Action? SelectionCleared;
    internal event Action? FrameDrawn;

    internal RegionCanvas(string accessibleName) => AutomationProperties.SetName(this, accessibleName);

    internal void Update(Mode panel, DisplaySplitPlan plan, SplitRegion[] regions, IReadOnlySet<int> highlighted,
        IReadOnlyDictionary<int,string>? names=null, int maxWidth = 3840, int maxHeight = 2160)
    {
        this.names=names;
        maxRegionWidth = maxWidth > 0 ? maxWidth : 3840;
        maxRegionHeight = maxHeight > 0 ? maxHeight : 2160;
        if (mode != panel || columns.Length != plan.ColumnWeights.Length + 1 || rows.Length != plan.RowWeights.Length + 1)
        {
            StopDrag();
            UpdateHover(null);
        }
        mode = panel;
        columns = DisplaySplitPlan.Edges(panel.Width, plan.ColumnWeights);
        rows = DisplaySplitPlan.Edges(panel.Height, plan.RowWeights);
        this.regions = regions;
        this.highlighted = highlighted;
        InvalidateVisual();
    }

    Rect Viewport()
    {
        if (mode is null || Bounds.Width <= 40 || Bounds.Height <= 40) return default;
        var scale = Math.Min((Bounds.Width - 40) / mode.Width, (Bounds.Height - 40) / mode.Height);
        var width = mode.Width * scale;
        var height = mode.Height * scale;
        return new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
    }

    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(BackgroundBrush, null, new Rect(Bounds.Size), 9, 9);
        var view = Viewport();
        if (mode is null || view.Width <= 0) return;
        var scale = view.Width / mode.Width;
        for(var index=0;index<regions.Length;index++)
        {
            var region=regions[index];
            var box = new Rect(view.X + region.X * scale, view.Y + region.Y * scale, region.Width * scale, region.Height * scale);
            var fitsReceiver = Math.Max(region.Width, region.Height) <= Math.Max(maxRegionWidth, maxRegionHeight) &&
                Math.Min(region.Width, region.Height) <= Math.Min(maxRegionWidth, maxRegionHeight);
            var supported = region.ModeSupported && fitsReceiver;
            var fill = region.Selected ? supported || regions.Length == 1 ? names!=null && index%2==1?SelectedAlt:SelectedBrush : WarningBrush : IdleBrush;
            context.DrawRectangle(fill, EdgePen, box);
            if (highlighted.Contains(region.Id) && box.Width > 5 && box.Height > 5)
                context.DrawRectangle(null, ActivePen, box.Deflate(2));
            if (box.Width < 26 || box.Height < 21) continue;
            var title=names?.GetValueOrDefault(region.Id)??region.Id.ToString();
            var value = box.Width >= 86 && box.Height >= 46 ? $"{title}\n{region.Width} × {region.Height}" : box.Width>=72?title:(names==null?region.Id:index+1).ToString();
            if (!labels.TryGetValue(region.Id, out var label) || label.Text != value)
                labels[region.Id] = label = (value, new FormattedText(value, CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, Typeface.Default, 13, Ink) { TextAlignment = TextAlignment.Center });
            using (context.PushClip(box.Deflate(2)))
                context.DrawText(label.Layout, new Point(box.Center.X - label.Layout.Width / 2, box.Center.Y - label.Layout.Height / 2));
        }
        if(names!=null && regions.Length<=9)
        {
            foreach(var r in regions)
            {
                if(r.X>0 && r.Height*scale>34)context.DrawRectangle(HandleBrush,null,new Rect(view.X+r.X*scale-2,view.Y+(r.Y+r.Height/2.0)*scale-12,4,24),2,2);
                if(r.Y>0 && r.Width*scale>34)context.DrawRectangle(HandleBrush,null,new Rect(view.X+(r.X+r.Width/2.0)*scale-12,view.Y+r.Y*scale-2,24,4),2,2);
            }
        }
        if ((drag?.Divider ?? hovered) is { } divider)
        {
            var edges = divider.Columns ? columns : rows;
            if (divider.Index < edges.Length - 1)
            {
                var pixel = edges[divider.Index];
                foreach (var region in regions)
                {
                    if (divider.Columns && region.X == pixel)
                        context.DrawLine(ActivePen, new Point(view.X + pixel * scale, view.Y + region.Y * scale),
                            new Point(view.X + pixel * scale, view.Y + (region.Y + region.Height) * scale));
                    if (!divider.Columns && region.Y == pixel)
                        context.DrawLine(ActivePen, new Point(view.X + region.X * scale, view.Y + pixel * scale),
                            new Point(view.X + (region.X + region.Width) * scale, view.Y + pixel * scale));
                }
            }
        }
        FrameDrawn?.Invoke();
    }

    Point ToPanel(Point point, Rect view) => new((point.X - view.X) * mode!.Width / view.Width,
        (point.Y - view.Y) * mode.Height / view.Height);

    Divider? Hit(Point location, Rect view)
    {
        if (mode is null || view.Width <= 0 || !view.Contains(location)) return null;
        var point = ToPanel(location, view);
        var distance = 8 * mode.Width / view.Width;
        Divider? result = null;
        for (var i = 1; i < columns.Length - 1; i++)
        {
            var delta = Math.Abs(point.X - columns[i]);
            if (delta >= distance || !regions.Any(r => r.X == columns[i] && point.Y >= r.Y && point.Y <= r.Y + r.Height)) continue;
            result = new Divider(true, i);
            distance = delta;
        }
        for (var i = 1; i < rows.Length - 1; i++)
        {
            var delta = Math.Abs(point.Y - rows[i]);
            if (delta >= distance || !regions.Any(r => r.Y == rows[i] && point.X >= r.X && point.X <= r.X + r.Width)) continue;
            result = new Divider(false, i);
            distance = delta;
        }
        return result;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var view = Viewport();
        var position = e.GetPosition(this);
        if (view.Width <= 0 || !view.Contains(position))
        {
            if (highlighted.Count > 0) SelectionCleared?.Invoke();
            return;
        }
        var point = ToPanel(position, view);
        if (Hit(position, view) is { } divider)
        {
            var edge = (divider.Columns ? columns : rows)[divider.Index];
            drag = new Drag(divider, view, edge - (divider.Columns ? point.X : point.Y), e.Pointer);
            e.Pointer.Capture(this);
            InvalidateVisual();
        }
        else if (regions.FirstOrDefault(r => r.Contains(point.X, point.Y)) is { } region)
            RegionClicked?.Invoke(region.Id, e.KeyModifiers.HasFlag(KeyModifiers.Control));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (drag is not { } current)
        {
            UpdateHover(Hit(e.GetPosition(this), Viewport()));
            return;
        }
        var point = ToPanel(e.GetPosition(this), current.View);
        var isColumn = current.Divider.Columns;
        var edges = (isColumn ? columns : rows).ToArray();
        var index = current.Divider.Index;
        if (index >= edges.Length - 1 || edges[index + 1] - edges[index - 1] < 4) return;
        var value = 2 * (int)Math.Round(((isColumn ? point.X : point.Y) + current.Offset) / 2);
        var next = Math.Clamp(value, edges[index - 1] + 2, edges[index + 1] - 2);
        if (next == edges[index]) {pendingRatio=null;return;}
        edges[index] = next;
        pendingRatio=(isColumn, SplitLayoutPresets.FromEdges(isColumn ? mode!.Width : mode!.Height, edges));
        if(framePending)return;
        if(TopLevel.GetTopLevel(this) is not {} top){FlushRatio();return;}
        framePending=true;
        top.RequestAnimationFrame(_=>{framePending=false;FlushRatio();});
    }

    void FlushRatio()
    {
        if(pendingRatio is not {} change || drag==null)return;
        pendingRatio=null;
        RatioDragged?.Invoke(change.Columns,change.Weights);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (drag is null || e.Pointer != drag.Pointer) return;
        FlushRatio();
        StopDrag();
        UpdateHover(Hit(e.GetPosition(this), Viewport()));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        pendingRatio=null;
        drag = null;
        InvalidateVisual();
    }

    void StopDrag()
    {
        if (drag is not { } current) return;
        pendingRatio=null;
        drag = null;
        if (current.Pointer.Captured == this) current.Pointer.Capture(null);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (drag is null) UpdateHover(null);
    }

    void UpdateHover(Divider? next)
    {
        if (hovered == next) return;
        hovered = next;
        Cursor = next is { } value ? value.Columns ? ColumnCursor : RowCursor : null;
        InvalidateVisual();
    }
}
