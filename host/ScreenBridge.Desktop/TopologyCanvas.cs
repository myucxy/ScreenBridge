using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed class TopologyCanvas : Control
{
    static readonly IBrush Background = Brush.Parse("#0A1425"), Local = Brush.Parse("#233147"), Remote = Brush.Parse("#143444");
    static readonly IPen Edge = new Pen(Brush.Parse("#426784")), Selected = new Pen(Brush.Parse("#76EAD4"), 2);
    static readonly IPen Guide = new Pen(Brush.Parse("#76EAD4"), 1, DashStyle.Dash);
    DesktopLayoutTile[] tiles = [];
    DesktopLayoutTile? selection, moving;
    SnapResult? ghost;
    Vector pan;
    Point pointerStart;
    IPointer? captured;
    double zoom = 1;
    Size overlayClearance = new(176, 54);
    DisplayRect extent;
    readonly Stack<DesktopLayoutTile> history=new();
    internal bool CanUndo=>history.Count>0;

    internal event Action<DesktopLayoutTile?>? SelectionChanged;
    internal event Action? PositionChanged;
    internal event Action<int>? ZoomChanged;

    internal TopologyCanvas() { ClipToBounds = true; Focusable=true; }

    internal void SetTiles(DesktopLayoutTile[] value)
    {
        var id = selection?.Id;
        history.Clear();
        tiles = value.ToArray();
        UpdateExtent();
        selection = tiles.FirstOrDefault(tile => tile.Id == id);
        SelectionChanged?.Invoke(selection);
        InvalidateVisual();
    }

    internal DesktopDisplayPosition[] Positions() => tiles.Where(tile => !tile.Physical)
        .Select(tile => new DesktopDisplayPosition(tile.Id, tile.X, tile.Y)).ToArray();

    internal DesktopLayoutTile? SelectedTile => selection;

    internal void SelectTile(string? id)
    {
        selection = id is null ? null : tiles.FirstOrDefault(tile => tile.Id == id);
        SelectionChanged?.Invoke(selection);
        InvalidateVisual();
    }

    internal bool NudgeSelected(int dx, int dy)
    {
        if (captured != null || selection is not { Physical: false } source) return false;
        var nx = Math.Clamp(source.X + dx, -32768, 32768);
        var ny = Math.Clamp(source.Y + dy, -32768, 32768);
        if (nx == source.X && ny == source.Y) return false;
        history.Push(source);
        tiles[Array.IndexOf(tiles, source)] = selection = source with { X = nx, Y = ny };
        SelectionChanged?.Invoke(selection);
        PositionChanged?.Invoke();
        InvalidateVisual();
        return true;
    }

    internal void Undo()
    {
        if(!history.TryPop(out var old))return;
        tiles[Array.FindIndex(tiles,tile=>tile.Id==old.Id)]=selection=old;
        SelectionChanged?.Invoke(selection);PositionChanged?.Invoke();InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if(captured!=null||tiles.Length==0)return;
        if(args.Key==Key.Z && args.KeyModifiers.HasFlag(KeyModifiers.Control)){Undo();args.Handled=true;return;}
        if(args.Key is Key.Space or Key.Enter)
        {
            selection=tiles[(Array.FindIndex(tiles,tile=>tile.Id==selection?.Id)+1)%tiles.Length];
            SelectionChanged?.Invoke(selection);InvalidateVisual();args.Handled=true;return;
        }
        if(selection is not {Physical:false} source || args.Key is not (Key.Left or Key.Up or Key.Down or Key.Right))return;
        var step=args.KeyModifiers.HasFlag(KeyModifiers.Shift)?10:1;
        var horizontal=args.Key==Key.Left?-step:args.Key==Key.Right?step:0;
        var vertical=args.Key==Key.Up?-step:args.Key==Key.Down?step:0;
        history.Push(source);
        tiles[Array.IndexOf(tiles,source)]=selection=source with {X=Math.Clamp(source.X+horizontal,-32768,32768),Y=Math.Clamp(source.Y+vertical,-32768,32768)};
        SelectionChanged?.Invoke(selection);PositionChanged?.Invoke();InvalidateVisual();args.Handled=true;
    }

    // A wide desktop usually fits above the toolbar; a tall one can use the full
    // height to its left. Button zoom uses the same center as the fitted desktop.
    Rect FitViewport
    {
        get
        {
            var width = Bounds.Width;
            var height = Bounds.Height;
            var top = Math.Min(24, height / 8);
            var above = new Rect(32, top, Math.Max(1, width - 64), Math.Max(1, height - top - overlayClearance.Height));
            var beside = new Rect(32, top, Math.Max(1, width - 32 - overlayClearance.Width), Math.Max(1, height - 2 * top));
            return FittedScale(beside) > FittedScale(above) ? beside : above;
        }
    }

    double FittedScale(Rect view) => Math.Min(view.Width / Math.Max(1, extent.Width), view.Height / Math.Max(1, extent.Height));

    internal void SetOverlayClearance(Size clearance)
    {
        if (overlayClearance == clearance) return;
        overlayClearance = clearance;
        InvalidateVisual();
    }

    internal void ZoomBy(double factor) => ZoomAt(FitViewport.Center, factor);

    internal void Fit()
    {
        pan = default;
        zoom = 1;
        UpdateExtent();
        ZoomChanged?.Invoke(100);
        InvalidateVisual();
    }

    void UpdateExtent()
    {
        if (tiles.Length == 0) return;
        var left = tiles.Min(tile => tile.X);
        var top = tiles.Min(tile => tile.Y);
        extent = new DisplayRect(left, top, tiles.Max(tile => tile.X + tile.Width) - left, tiles.Max(tile => tile.Y + tile.Height) - top);
    }

    (double Scale, Point Origin) View()
    {
        var view = FitViewport;
        var scale = FittedScale(view) * zoom;
        return (scale, view.Center - new Vector((extent.X + extent.Width / 2d) * scale, (extent.Y + extent.Height / 2d) * scale) + pan);
    }

    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(Background, Edge, new Rect(Bounds.Size), 9, 9);
        if (tiles.Length == 0) return;
        var (scale, origin) = View();
        foreach (var tile in tiles)
        {
            var rect = Project(tile, scale, origin);
            context.DrawRectangle(tile.Physical ? Local : Remote, tile.Id == selection?.Id ? Selected : Edge, rect, 7, 7);
            var label = new FormattedText(rect.Width >= 106 ? $"{tile.Badge} · {tile.Title}" : tile.Badge, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, Typeface.Default, 13, Brushes.White);
            if(label.Width>rect.Width-10)label=new FormattedText(tile.Badge,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,Typeface.Default,16,Brushes.White);
            using var clip = context.PushClip(rect);
            context.DrawText(label, new Point(rect.X + Math.Max(4, (rect.Width - label.Width) / 2), rect.Center.Y - label.Height / 2));
        }
        if (moving is not { } source || ghost is not { } snapped) return;
        context.DrawRectangle(null, Guide, Project(source with { X = snapped.X, Y = snapped.Y }, scale, origin), 7, 7);
        foreach (var line in snapped.Guides)
        {
            var from = line.Vertical ? new Point(line.Coord, line.Start) : new Point(line.Start, line.Coord);
            var to = line.Vertical ? new Point(line.Coord, line.End) : new Point(line.End, line.Coord);
            context.DrawLine(Guide, origin + new Vector(from.X * scale, from.Y * scale), origin + new Vector(to.X * scale, to.Y * scale));
        }
    }

    static Rect Project(DesktopLayoutTile tile, double scale, Point origin) => new(origin.X + tile.X * scale,
        origin.Y + tile.Y * scale, tile.Width * scale, tile.Height * scale);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (tiles.Length == 0 || captured is not null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed) return;
        var (scale, origin) = View();
        var selected = point.Properties.IsMiddleButtonPressed ? null : tiles.LastOrDefault(tile => Project(tile, scale, origin).Contains(point.Position));
        if (selected is null && e.ClickCount == 2) { Fit(); return; }
        selection = selected;
        Focus();
        SelectionChanged?.Invoke(selection);
        InvalidateVisual();
        if (selected?.Physical == true) return;
        moving = selected;
        captured = e.Pointer;
        pointerStart = point.Position;
        captured.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (captured != e.Pointer) return;
        var point = e.GetPosition(this);
        var delta = point - pointerStart;
        if (moving is { } source)
        {
            if (ghost is null && Math.Abs(delta.X) + Math.Abs(delta.Y) < 3) return;
            var scale = View().Scale;
            var other = tiles.Where(tile => tile.Id != source.Id).Select(tile => new DisplayRect(tile.X, tile.Y, tile.Width, tile.Height)).ToArray();
            var rawX = Math.Clamp(source.X + (int)Math.Round(delta.X / scale), -32768, 32768);
            var rawY = Math.Clamp(source.Y + (int)Math.Round(delta.Y / scale), -32768, 32768);
            var snapped = DisplayTopologyEngine.SnapDrag(rawX, rawY, source.Width, source.Height, other, scale);
            ghost = snapped with { X = Math.Clamp(snapped.X, -32768, 32768), Y = Math.Clamp(snapped.Y, -32768, 32768) };
        }
        else
        {
            pan += delta;
            pointerStart = point;
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (captured != e.Pointer) return;
        if (moving is { } source && ghost is { } snapped)
        {
            var clampedX = Math.Clamp(snapped.X, -32768, 32768);
            var clampedY = Math.Clamp(snapped.Y, -32768, 32768);
            if (source.X != clampedX || source.Y != clampedY)
            {
                history.Push(source);
                selection = source with { X = clampedX, Y = clampedY };
                tiles[Array.IndexOf(tiles, source)] = selection;
                SelectionChanged?.Invoke(selection);
                PositionChanged?.Invoke();
            }
        }
        ClearDrag();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); ClearDrag(); }

    void ClearDrag()
    {
        var pointer = captured;
        captured = null;
        moving = null;
        ghost = null;
        if (pointer?.Captured == this) pointer.Capture(null);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ZoomAt(e.GetPosition(this), e.Delta.Y > 0 ? 1.22 : 1 / 1.22);
        e.Handled = true;
    }

    void ZoomAt(Point anchor, double factor)
    {
        if (tiles.Length == 0 || captured is not null) return;
        var previous = View();
        zoom = Math.Clamp(zoom * factor, .4, 2.5);
        var next = View();
        pan += anchor - (next.Origin + (anchor - previous.Origin) * (next.Scale / previous.Scale));
        ZoomChanged?.Invoke((int)Math.Round(zoom * 100));
        InvalidateVisual();
    }
}
