using System.Drawing.Drawing2D;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed record CanvasDisplayTile(
    string Id,
    string Badge,
    string Title,
    string Subtitle,
    DisplayRect Rect,
    bool Physical,
    bool Primary,
    string? DeviceName = null);

sealed class DisplayLayoutCanvas : Control
{
    readonly List<CanvasDisplayTile> _tiles = [];
    readonly List<SnapGuide> _guides = [];
    readonly System.Windows.Forms.Timer _edgePanTimer = new() { Interval = 25 };
    string? _selectedId;
    string? _hoveredId;
    string? _draggingId;
    Point _lastDragCursor;
    double _dragGrabOffsetWorldX;
    double _dragGrabOffsetWorldY;
    DisplayRect _dragOriginRect;
    DisplayRect? _ghostDropRect;
    bool _panning;
    Point _panStartScreen;
    float _panStartOffsetX;
    float _panStartOffsetY;
    double _fitScale = 0.1;
    double _scale = 0.1;
    double _zoomFactor = 1.0;
    float _offsetX;
    float _offsetY;
    bool _viewportLocked;
    bool _userTransformedViewport;
    int _hoveredHudButton = -1; // 0 = -, 1 = +, 2 = Fit
    RectangleF _hudMinusRect;
    RectangleF _hudPlusRect;
    RectangleF _hudFitRect;
    RectangleF _hudBarRect;

    const double MinScale = 0.015;
    const double MaxScale = 0.45;
    const double MinZoomFactor = 0.40;
    const double MaxZoomFactor = 2.50;

    internal event EventHandler? LayoutChanged;
    internal event EventHandler<CanvasDisplayTile?>? SelectionChanged;

    internal DisplayLayoutCanvas()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable,
            true);
        DoubleBuffered = true;
        BackColor = ScreenBridgeTheme.DetailFill;
        ForeColor = ScreenBridgeTheme.Ink;
        TabStop = true;
        _edgePanTimer.Tick += (_, _) => OnEdgePanTick();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _edgePanTimer.Stop();
            _edgePanTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    internal int ZoomPercent => Math.Max(10, (int)Math.Round(_zoomFactor * 100.0));
    internal double CurrentScale => _scale;
    internal DisplayRect? GhostDropRect => _ghostDropRect;
    internal bool IsDragging => _draggingId is not null || _panning;

    internal void ZoomIn() => ZoomAt(new PointF(ClientSize.Width / 2f, ClientSize.Height / 2f), 1.22);
    internal void ZoomOut() => ZoomAt(new PointF(ClientSize.Width / 2f, ClientSize.Height / 2f), 1.0 / 1.22);

    internal void ResetView()
    {
        _zoomFactor = 1.0;
        _userTransformedViewport = false;
        ComputeViewport();
        Invalidate();
    }

    internal void ZoomAt(PointF anchorCanvas, double factor)
    {
        if (_tiles.Count == 0 || _fitScale <= 0) return;
        var worldX = (anchorCanvas.X - _offsetX) / _scale;
        var worldY = (anchorCanvas.Y - _offsetY) / _scale;

        var nextZoom = Math.Clamp(_zoomFactor * factor, MinZoomFactor, MaxZoomFactor);
        var nextScale = Math.Clamp(_fitScale * nextZoom, MinScale, MaxScale);
        _scale = nextScale;
        _zoomFactor = _fitScale > 0 ? Math.Clamp(_scale / _fitScale, MinZoomFactor, MaxZoomFactor) : 1.0;
        _offsetX = anchorCanvas.X - (float)(worldX * _scale);
        _offsetY = anchorCanvas.Y - (float)(worldY * _scale);
        _userTransformedViewport = Math.Abs(_zoomFactor - 1.0) > 0.01;
        Invalidate();
    }

    internal IReadOnlyList<CanvasDisplayTile> Tiles => _tiles;

    internal CanvasDisplayTile? SelectedTile =>
        _selectedId is null ? null : _tiles.FirstOrDefault(t => StringComparer.Ordinal.Equals(t.Id, _selectedId));

    internal void SetTiles(IEnumerable<CanvasDisplayTile> tiles, string? preserveSelectionId = null)
    {
        var incoming = tiles.ToList();
        var sameTopology = _tiles.Count == incoming.Count &&
            _tiles.Zip(incoming).All(pair =>
                StringComparer.Ordinal.Equals(pair.First.Id, pair.Second.Id) &&
                pair.First.Rect == pair.Second.Rect &&
                pair.First.Physical == pair.Second.Physical &&
                pair.First.Primary == pair.Second.Primary);

        var previousSelected = preserveSelectionId ?? _selectedId;
        var savedZoom = _zoomFactor;
        var savedOffsetX = _offsetX;
        var savedOffsetY = _offsetY;
        var savedTransformed = _userTransformedViewport;

        _tiles.Clear();
        _tiles.AddRange(incoming);
        _guides.Clear();
        if (_draggingId is not null || _panning)
        {
            _draggingId = null;
            _panning = false;
            Capture = false;
            Cursor = Cursors.Default;
        }
        _ghostDropRect = null;
        _edgePanTimer.Stop();
        _viewportLocked = false;
        _selectedId = previousSelected is not null && _tiles.Any(t => StringComparer.Ordinal.Equals(t.Id, previousSelected))
            ? previousSelected
            : _tiles.FirstOrDefault(t => !t.Physical)?.Id ?? _tiles.FirstOrDefault()?.Id;

        if (sameTopology && savedTransformed)
        {
            _zoomFactor = savedZoom;
            _userTransformedViewport = true;
            _offsetX = savedOffsetX;
            _offsetY = savedOffsetY;
        }
        else
        {
            _zoomFactor = 1.0;
            _userTransformedViewport = false;
            ComputeViewport();
        }
        Invalidate();
        SelectionChanged?.Invoke(this, SelectedTile);
    }

    internal Dictionary<string, DisplayRect> ReadExtendedRects() =>
        _tiles.Where(t => !t.Physical).ToDictionary(t => t.Id, t => t.Rect, StringComparer.Ordinal);

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (!_viewportLocked && !_userTransformedViewport) ComputeViewport();
        Invalidate();
    }

    void ComputeViewport()
    {
        if (_tiles.Count == 0 || ClientSize.Width <= 20 || ClientSize.Height <= 20)
        {
            _fitScale = 0.1;
            _scale = 0.1;
            _offsetX = ClientSize.Width / 2f;
            _offsetY = ClientSize.Height / 2f;
            return;
        }

        var minX = _tiles.Min(t => t.Rect.X);
        var minY = _tiles.Min(t => t.Rect.Y);
        var maxX = _tiles.Max(t => t.Rect.Right);
        var maxY = _tiles.Max(t => t.Rect.Bottom);

        // Reserve generous virtual drag headroom around existing tiles so users can drag screens
        // freely above, below, left, or right of the primary monitor without hitting the canvas border.
        var avgW = Math.Max(640, (int)Math.Round(_tiles.Average(t => t.Rect.Width)));
        var avgH = Math.Max(480, (int)Math.Round(_tiles.Average(t => t.Rect.Height)));
        var hasExtended = _tiles.Any(t => !t.Physical);
        var headroomX = hasExtended ? (int)(avgW * 0.55) : (int)(avgW * 0.25);
        var headroomY = hasExtended ? (int)(avgH * 0.55) : (int)(avgH * 0.25);

        var worldMinX = minX - headroomX;
        var worldMinY = minY - headroomY;
        var worldW = Math.Max(640, (maxX - minX) + headroomX * 2);
        var worldH = Math.Max(480, (maxY - minY) + headroomY * 2);

        var padX = Math.Max(20, (int)(ClientSize.Width * 0.05));
        var padTop = Math.Clamp((int)(ClientSize.Height * 0.05), 10, 20);
        var reserveBottom = _tiles.All(t => t.Physical) ? LogicalToDeviceUnits(38) : LogicalToDeviceUnits(28);
        var padBottom = Math.Max(10, padTop) + reserveBottom;
        var availW = Math.Max(80, ClientSize.Width - padX * 2);
        var availH = Math.Max(24, ClientSize.Height - padTop - padBottom);

        _fitScale = Math.Clamp(Math.Min((double)availW / worldW, (double)availH / worldH), MinScale, 0.30);
        _scale = Math.Clamp(_fitScale * _zoomFactor, MinScale, MaxScale);

        var drawnW = (float)(worldW * _scale);
        var drawnH = (float)(worldH * _scale);
        _offsetX = (ClientSize.Width - drawnW) / 2f - (float)(worldMinX * _scale);
        _offsetY = padTop + (availH - drawnH) / 2f - (float)(worldMinY * _scale);
    }

    RectangleF WorldToCanvas(DisplayRect r) => new(
        _offsetX + (float)(r.X * _scale),
        _offsetY + (float)(r.Y * _scale),
        Math.Max(24f, (float)(r.Width * _scale)),
        Math.Max(18f, (float)(r.Height * _scale)));

    CanvasDisplayTile? HitTest(Point pt)
    {
        // Prefer extended tiles on top, then physical tiles.
        for (var i = _tiles.Count - 1; i >= 0; i--)
        {
            if (_tiles[i].Physical) continue;
            if (WorldToCanvas(_tiles[i].Rect).Contains(pt)) return _tiles[i];
        }
        for (var i = _tiles.Count - 1; i >= 0; i--)
        {
            if (!_tiles[i].Physical) continue;
            if (WorldToCanvas(_tiles[i].Rect).Contains(pt)) return _tiles[i];
        }
        return null;
    }

    int HitTestHud(Point pt)
    {
        if (_hudMinusRect.Contains(pt)) return 0;
        if (_hudPlusRect.Contains(pt)) return 1;
        if (_hudFitRect.Contains(pt)) return 2;
        return -1;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_tiles.Count == 0 || e.Delta == 0) return;
        var steps = e.Delta / 120.0;
        var factor = Math.Pow(1.15, steps);
        ZoomAt(e.Location, factor);
        if (_draggingId is not null)
            UpdateDragPosition(_lastDragCursor);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (HitTestHud(e.Location) >= 0) return;
        if (HitTest(e.Location) is null) ResetView();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        if (e.Button == MouseButtons.Middle)
        {
            StartPan(e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        var hud = HitTestHud(e.Location);
        if (hud >= 0)
        {
            if (hud == 0) ZoomOut();
            else if (hud == 1) ZoomIn();
            else ResetView();
            return;
        }

        var hit = HitTest(e.Location);
        if (hit is null)
        {
            StartPan(e.Location);
            return;
        }

        _selectedId = hit.Id;
        SelectionChanged?.Invoke(this, hit);

        if (!hit.Physical)
        {
            _draggingId = hit.Id;
            _lastDragCursor = e.Location;
            _dragOriginRect = hit.Rect;
            _dragGrabOffsetWorldX = (e.X - _offsetX) / _scale - hit.Rect.X;
            _dragGrabOffsetWorldY = (e.Y - _offsetY) / _scale - hit.Rect.Y;
            _ghostDropRect = ComputeDropPreviewRect(hit.Id);
            _viewportLocked = true;
            Capture = true;
            Cursor = Cursors.SizeAll;
            _edgePanTimer.Start();
        }
        Invalidate();
    }

    void StartPan(Point location)
    {
        _panning = true;
        _panStartScreen = location;
        _panStartOffsetX = _offsetX;
        _panStartOffsetY = _offsetY;
        Capture = true;
        Cursor = Cursors.Hand;
    }

    void UpdateDragPosition(Point cursor)
    {
        if (_draggingId is null) return;
        var idx = _tiles.FindIndex(t => StringComparer.Ordinal.Equals(t.Id, _draggingId));
        if (idx < 0) return;

        var tile = _tiles[idx];
        var cursorWorldX = (cursor.X - _offsetX) / _scale;
        var cursorWorldY = (cursor.Y - _offsetY) / _scale;
        var rawX = (int)Math.Round(cursorWorldX - _dragGrabOffsetWorldX);
        var rawY = (int)Math.Round(cursorWorldY - _dragGrabOffsetWorldY);

        var others = _tiles.Where(t => !StringComparer.Ordinal.Equals(t.Id, tile.Id)).Select(t => t.Rect).ToArray();
        var snapped = DisplayTopologyEngine.SnapDrag(rawX, rawY, tile.Rect.Width, tile.Rect.Height, others, _scale);

        _tiles[idx] = tile with { Rect = new DisplayRect(snapped.X, snapped.Y, tile.Rect.Width, tile.Rect.Height) };
        _guides.Clear();
        _guides.AddRange(snapped.Guides);
        _ghostDropRect = ComputeDropPreviewRect(tile.Id);
        SelectionChanged?.Invoke(this, _tiles[idx]);
        Invalidate();
    }

    void OnEdgePanTick()
    {
        if (_draggingId is null || IsDisposed || ClientSize.Width <= 40 || ClientSize.Height <= 40)
        {
            _edgePanTimer.Stop();
            return;
        }
        var idx = _tiles.FindIndex(t => StringComparer.Ordinal.Equals(t.Id, _draggingId));
        if (idx < 0) return;

        // Drive edge-pan strictly from cursor proximity to canvas borders so moving the pointer back
        // toward the interior stops scrolling immediately (never runaway-scrolls on tile edges).
        var margin = Math.Max(22f, LogicalToDeviceUnits(28));
        var panX = 0f;
        var panY = 0f;

        if (_lastDragCursor.X < margin)
            panX = Math.Clamp((margin - _lastDragCursor.X) * 0.45f, 3f, 18f);
        else if (_lastDragCursor.X > ClientSize.Width - margin)
            panX = -Math.Clamp((_lastDragCursor.X - (ClientSize.Width - margin)) * 0.45f, 3f, 18f);

        if (_lastDragCursor.Y < margin)
            panY = Math.Clamp((margin - _lastDragCursor.Y) * 0.45f, 3f, 18f);
        else if (_lastDragCursor.Y > ClientSize.Height - margin)
            panY = -Math.Clamp((_lastDragCursor.Y - (ClientSize.Height - margin)) * 0.45f, 3f, 18f);

        if (Math.Abs(panX) > 0.1f || Math.Abs(panY) > 0.1f)
        {
            _offsetX += panX;
            _offsetY += panY;

            // If all tiles together no longer fit comfortably in the viewport while dragging outward,
            // gently zoom out anchored at the cursor so both anchors and dragged tile stay visible.
            var allMinX = _tiles.Min(t => t.Rect.X);
            var allMinY = _tiles.Min(t => t.Rect.Y);
            var allMaxX = _tiles.Max(t => t.Rect.Right);
            var allMaxY = _tiles.Max(t => t.Rect.Bottom);
            var spanW = (allMaxX - allMinX) * _scale;
            var spanH = (allMaxY - allMinY) * _scale;
            if ((spanW > ClientSize.Width * 0.86 || spanH > ClientSize.Height * 0.82) && _scale > MinScale * 1.15)
            {
                var anchor = new PointF(_lastDragCursor.X, _lastDragCursor.Y);
                var worldAx = (anchor.X - _offsetX) / _scale;
                var worldAy = (anchor.Y - _offsetY) / _scale;
                _scale = Math.Max(MinScale, _scale * 0.985);
                if (_fitScale > 0) _zoomFactor = Math.Clamp(_scale / _fitScale, MinZoomFactor, MaxZoomFactor);
                _offsetX = anchor.X - (float)(worldAx * _scale);
                _offsetY = anchor.Y - (float)(worldAy * _scale);
            }
            UpdateDragPosition(_lastDragCursor);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_panning)
        {
            _offsetX = _panStartOffsetX + (e.X - _panStartScreen.X);
            _offsetY = _panStartOffsetY + (e.Y - _panStartScreen.Y);
            _userTransformedViewport = true;
            Invalidate();
            return;
        }
        if (_draggingId is not null)
        {
            _lastDragCursor = e.Location;
            UpdateDragPosition(e.Location);
            return;
        }

        var hud = HitTestHud(e.Location);
        if (hud != _hoveredHudButton)
        {
            _hoveredHudButton = hud;
            Invalidate();
        }
        if (hud >= 0)
        {
            if (_hoveredId is not null) { _hoveredId = null; Invalidate(); }
            Cursor = Cursors.Hand;
            return;
        }

        var hovered = HitTest(e.Location);
        var nextHover = hovered?.Id;
        if (!StringComparer.Ordinal.Equals(_hoveredId, nextHover))
        {
            _hoveredId = nextHover;
            Invalidate();
        }
        Cursor = hovered is { Physical: false } ? Cursors.SizeAll : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_panning)
        {
            _panning = false;
            Capture = false;
            Cursor = Cursors.Default;
            return;
        }
        if (_draggingId is null) return;
        CommitDrag();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_panning && !Capture)
        {
            _panning = false;
            Cursor = Cursors.Default;
        }
        if (_draggingId is not null && !Capture)
            CommitDrag();
    }

    void CommitDrag()
    {
        var draggedId = _draggingId;
        _draggingId = null;
        _ghostDropRect = null;
        _edgePanTimer.Stop();
        _viewportLocked = false;
        _guides.Clear();
        Capture = false;
        Cursor = Cursors.Default;

        if (draggedId is not null)
        {
            var moved = CompactTiles(draggedId);
            if (!_userTransformedViewport)
            {
                _zoomFactor = 1.0;
                ComputeViewport();
            }
            Invalidate();
            SelectionChanged?.Invoke(this, SelectedTile);
            if (moved) LayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    DisplayRect? ComputeDropPreviewRect(string draggedId)
    {
        var physicals = _tiles.Where(t => t.Physical).ToArray();
        if (physicals.Length == 0) return null;
        var primary = (physicals.FirstOrDefault(p => p.Primary) ?? physicals[0]).Rect;
        var fixedAnchors = physicals.Select(p => p.Rect).ToArray();
        var extended = _tiles.Where(t => !t.Physical).ToArray();
        var dragged = extended.FirstOrDefault(t => StringComparer.Ordinal.Equals(t.Id, draggedId));
        if (dragged is null) return null;
        var stationary = extended.Where(t => !StringComparer.Ordinal.Equals(t.Id, draggedId)).ToArray();

        if (stationary.Length > 0 && AreValidlyAnchored(fixedAnchors, stationary.Select(t => t.Rect).ToArray()))
        {
            var obstacles = fixedAnchors.Concat(stationary.Select(t => t.Rect)).ToArray();
            var resolved = DisplayTopologyEngine.ResolveAndCompact(
                obstacles,
                primary,
                [new MovableDisplay(dragged.Id, dragged.Rect, HasSavedPosition: true)]);
            return resolved[0].Rect;
        }
        var movables = extended.Select(t => new MovableDisplay(t.Id, t.Rect, HasSavedPosition: true)).ToArray();
        var all = DisplayTopologyEngine.ResolveAndCompact(fixedAnchors, primary, movables);
        return all.FirstOrDefault(r => StringComparer.Ordinal.Equals(r.Id, draggedId))?.Rect;
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down or
            (Keys.Left | Keys.Shift) or (Keys.Right | Keys.Shift) or (Keys.Up | Keys.Shift) or (Keys.Down | Keys.Shift) ||
        base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_draggingId is not null) return;
        var selected = SelectedTile;
        if (selected is null || selected.Physical) return;

        var step = e.Shift ? 128 : 32;
        var dx = e.KeyCode == Keys.Left ? -step : e.KeyCode == Keys.Right ? step : 0;
        var dy = e.KeyCode == Keys.Up ? -step : e.KeyCode == Keys.Down ? step : 0;
        if (dx == 0 && dy == 0) return;

        var idx = _tiles.FindIndex(t => StringComparer.Ordinal.Equals(t.Id, selected.Id));
        if (idx < 0) return;
        _tiles[idx] = selected with { Rect = new DisplayRect(selected.Rect.X + dx, selected.Rect.Y + dy, selected.Rect.Width, selected.Rect.Height) };
        CompactTiles(selected.Id);
        ComputeViewport();
        Invalidate();
        SelectionChanged?.Invoke(this, SelectedTile);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    bool CompactTiles(string? prioritizedId)
    {
        var physicals = _tiles.Where(t => t.Physical).ToArray();
        if (physicals.Length == 0) return false;
        var primary = (physicals.FirstOrDefault(p => p.Primary) ?? physicals[0]).Rect;
        var fixedAnchors = physicals.Select(p => p.Rect).ToArray();
        var extended = _tiles.Where(t => !t.Physical).ToArray();
        if (extended.Length == 0) return false;

        Dictionary<string, DisplayRect> byId;
        var prioritizedTile = prioritizedId is not null
            ? extended.FirstOrDefault(t => StringComparer.Ordinal.Equals(t.Id, prioritizedId))
            : null;
        var stationary = prioritizedTile is not null
            ? extended.Where(t => !StringComparer.Ordinal.Equals(t.Id, prioritizedTile.Id)).ToArray()
            : [];

        // Keep stationary extended tiles fixed in place while resolving only the dragged/nudged tile around them,
        // falling back to full compaction only if stationary tiles themselves are disconnected or overlapping.
        if (prioritizedTile is not null && stationary.Length > 0 && AreValidlyAnchored(fixedAnchors, stationary.Select(t => t.Rect).ToArray()))
        {
            var obstacles = fixedAnchors.Concat(stationary.Select(t => t.Rect)).ToArray();
            var singleResolved = DisplayTopologyEngine.ResolveAndCompact(
                obstacles,
                primary,
                [new MovableDisplay(prioritizedTile.Id, prioritizedTile.Rect, HasSavedPosition: true)]);
            byId = stationary.ToDictionary(t => t.Id, t => t.Rect, StringComparer.Ordinal);
            byId[prioritizedTile.Id] = singleResolved[0].Rect;
        }
        else
        {
            var movables = extended.Select(t => new MovableDisplay(t.Id, t.Rect, HasSavedPosition: true)).ToArray();
            byId = DisplayTopologyEngine.ResolveAndCompact(fixedAnchors, primary, movables)
                .ToDictionary(r => r.Id, r => r.Rect, StringComparer.Ordinal);
        }

        var changed = false;
        for (var i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (t.Physical || !byId.TryGetValue(t.Id, out var nextRect)) continue;
            if (nextRect != t.Rect)
            {
                _tiles[i] = t with { Rect = nextRect };
                changed = true;
            }
        }
        return changed || (prioritizedId is not null && byId.TryGetValue(prioritizedId, out var finalRect) && finalRect != _dragOriginRect);
    }

    static bool AreValidlyAnchored(IReadOnlyList<DisplayRect> fixedAnchors, IReadOnlyList<DisplayRect> stationary)
    {
        var connected = new List<DisplayRect>(fixedAnchors);
        var remaining = new List<DisplayRect>(stationary);
        for (var i = 0; i < remaining.Count; i++)
        {
            for (var j = i + 1; j < remaining.Count; j++)
                if (remaining[i].Intersects(remaining[j])) return false;
            foreach (var anchor in fixedAnchors)
                if (remaining[i].Intersects(anchor)) return false;
        }
        var progressed = true;
        while (remaining.Count > 0 && progressed)
        {
            progressed = false;
            for (var i = remaining.Count - 1; i >= 0; i--)
            {
                if (connected.Any(c => remaining[i].TouchesSufficiently(c)))
                {
                    connected.Add(remaining[i]);
                    remaining.RemoveAt(i);
                    progressed = true;
                }
            }
        }
        return remaining.Count == 0;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var highContrast = SystemInformation.HighContrast;
        var bg = highContrast ? SystemColors.Window : ScreenBridgeTheme.DetailFill;
        var borderColor = highContrast ? SystemColors.WindowFrame : ScreenBridgeTheme.DetailBorder;

        var outer = new RectangleF(0.5f, 0.5f, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using (var path = RoundedPath(outer, 10f))
        {
            using (var fill = new SolidBrush(bg)) g.FillPath(fill, path);
            if (!highContrast) DrawDotGrid(g, path);
            using var pen = new Pen(borderColor, 1f);
            g.DrawPath(pen, path);
        }

        // Draw snap guide lines behind the dragged tile.
        if (_guides.Count > 0)
        {
            using var guidePen = new Pen(highContrast ? SystemColors.Highlight : ScreenBridgeTheme.Accent, 1.5f)
            {
                DashStyle = DashStyle.Dash
            };
            foreach (var guide in _guides)
            {
                if (guide.Vertical)
                {
                    var x = _offsetX + (float)(guide.Coord * _scale);
                    var y1 = _offsetY + (float)(guide.Start * _scale) - 14f;
                    var y2 = _offsetY + (float)(guide.End * _scale) + 14f;
                    g.DrawLine(guidePen, x, y1, x, y2);
                }
                else
                {
                    var y = _offsetY + (float)(guide.Coord * _scale);
                    var x1 = _offsetX + (float)(guide.Start * _scale) - 14f;
                    var x2 = _offsetX + (float)(guide.End * _scale) + 14f;
                    g.DrawLine(guidePen, x1, y, x2, y);
                }
            }
        }

        // Draw live ghost drop preview behind the dragged tile so the user sees the exact snap target before releasing.
        if (_draggingId is not null && _ghostDropRect is { } ghost)
        {
            var ghostCanvas = WorldToCanvas(ghost);
            using var ghostPath = RoundedPath(ghostCanvas, 8f);
            if (!highContrast)
            {
                using var ghostFill = new SolidBrush(Color.FromArgb(46, ScreenBridgeTheme.Accent.R, ScreenBridgeTheme.Accent.G, ScreenBridgeTheme.Accent.B));
                g.FillPath(ghostFill, ghostPath);
            }
            using var ghostPen = new Pen(highContrast ? SystemColors.Highlight : ScreenBridgeTheme.Accent, 1.8f)
            {
                DashStyle = DashStyle.Dash
            };
            g.DrawPath(ghostPen, ghostPath);
        }

        // Draw physical tiles first, then non-dragged extended tiles, then dragged tile on top.
        var drawOrder = _tiles
            .OrderBy(t => StringComparer.Ordinal.Equals(t.Id, _draggingId) ? 2 : t.Physical ? 0 : 1)
            .ToArray();

        foreach (var tile in drawOrder)
            DrawTile(g, tile, highContrast);

        // Draw floating zoom controls in bottom-right corner when tiles exist.
        if (_tiles.Count > 0 && ClientSize.Width >= LogicalToDeviceUnits(220) && ClientSize.Height >= LogicalToDeviceUnits(80))
            DrawZoomHud(g, highContrast);

        // Helpful subtle footer hint when no extended screens are connected yet.
        if (_tiles.All(t => t.Physical))
        {
            var hint = Text(
                "当前暂无已连接的扩展屏。请先在左侧接收端页面勾选并连接显示器。",
                "No extended displays are connected yet. Select and connect displays on a receiver page first.");
            var padH = LogicalToDeviceUnits(16);
            var hintH = LogicalToDeviceUnits(34);
            var hintBottom = LogicalToDeviceUnits(6);
            var hintRect = new Rectangle(padH, Math.Max(LogicalToDeviceUnits(8), Height - hintH - hintBottom), Math.Max(1, Width - padH * 2), hintH);
            TextRenderer.DrawText(
                g,
                hint,
                Font,
                hintRect,
                highContrast ? SystemColors.GrayText : ScreenBridgeTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
        }
    }

    void DrawDotGrid(Graphics g, GraphicsPath clipPath)
    {
        var state = g.Save();
        g.SetClip(clipPath);
        const int spacing = 22;
        using var dotBrush = new SolidBrush(Color.FromArgb(44, 66, 92));
        for (var y = spacing; y < Height; y += spacing)
        {
            for (var x = spacing; x < Width; x += spacing)
                g.FillRectangle(dotBrush, x, y, 1.5f, 1.5f);
        }
        g.Restore(state);
    }

    void DrawTile(Graphics g, CanvasDisplayTile tile, bool highContrast)
    {
        var rect = WorldToCanvas(tile.Rect);
        var isSelected = StringComparer.Ordinal.Equals(tile.Id, _selectedId);
        var isHovered = StringComparer.Ordinal.Equals(tile.Id, _hoveredId);
        var isDragging = StringComparer.Ordinal.Equals(tile.Id, _draggingId);

        Color fillColor;
        Color outlineColor;
        float outlineWidth;
        if (highContrast)
        {
            fillColor = isSelected ? SystemColors.Highlight : SystemColors.ButtonFace;
            outlineColor = isSelected ? SystemColors.HighlightText : SystemColors.WindowFrame;
            outlineWidth = isSelected ? 2f : 1f;
        }
        else if (tile.Physical)
        {
            fillColor = isSelected ? Color.FromArgb(42, 62, 88) : ScreenBridgeTheme.NeutralFill;
            outlineColor = isSelected ? ScreenBridgeTheme.SecondaryInk : ScreenBridgeTheme.Border;
            outlineWidth = isSelected ? 1.8f : 1.2f;
        }
        else
        {
            fillColor = isDragging ? Color.FromArgb(30, 74, 92)
                : isHovered ? ScreenBridgeTheme.ButtonHover
                : ScreenBridgeTheme.SelectedSurface;
            outlineColor = isDragging || isSelected ? ScreenBridgeTheme.Accent : ScreenBridgeTheme.HeaderBorder;
            outlineWidth = isDragging || isSelected ? 2.2f : 1.4f;
        }

        using var path = RoundedPath(rect, 8f);
        using (var fill = new SolidBrush(fillColor)) g.FillPath(fill, path);
        using (var pen = new Pen(outlineColor, outlineWidth))
        {
            if (tile.Physical && !isSelected) pen.DashStyle = DashStyle.Solid;
            g.DrawPath(pen, path);
        }

        var inkColor = highContrast
            ? (isSelected ? SystemColors.HighlightText : SystemColors.ControlText)
            : ScreenBridgeTheme.Ink;
        var mutedColor = highContrast
            ? (isSelected ? SystemColors.HighlightText : SystemColors.GrayText)
            : ScreenBridgeTheme.Muted;

        var pad = 8;
        var inner = Rectangle.Round(RectangleF.Inflate(rect, -pad, -pad));
        if (inner.Width < 20 || inner.Height < 16) return;

        // Top-left badge (e.g., "1" or "2") + top-right tag ("主屏 · 固定" / "扩展")
        var badgePixelSize = Math.Clamp(rect.Height * 0.24f, 12f, 24f);
        using var badgeFont = new Font(Font.FontFamily, badgePixelSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var smallFont = new Font(Font.FontFamily, Math.Clamp(Font.Size - 1f, 8f, 9.5f), FontStyle.Regular);

        var badgeText = tile.Badge;
        var tagText = tile.Physical
            ? (tile.Primary ? Text("主屏 · 固定", "Primary · Fixed") : Text("本机 · 固定", "Local · Fixed"))
            : Text("扩展屏", "Extended");

        var topRowH = Math.Min(inner.Height, (int)Math.Ceiling(badgePixelSize * 1.4f));
        var topRow = new Rectangle(inner.Left, inner.Top, inner.Width, topRowH);
        TextRenderer.DrawText(g, badgeText, badgeFont, topRow, tile.Physical ? inkColor : (highContrast ? inkColor : ScreenBridgeTheme.Accent),
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding);

        if (inner.Width > 95)
        {
            TextRenderer.DrawText(g, tagText, smallFont, topRow, mutedColor,
                TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        var bodyTop = topRow.Bottom + 2;
        var bodyHeight = inner.Bottom - bodyTop;
        if (bodyHeight >= 14)
        {
            var titleRect = new Rectangle(inner.Left, bodyTop, inner.Width, Math.Min(bodyHeight, 20));
            TextRenderer.DrawText(g, tile.Title, smallFont, titleRect, inkColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            var subTop = titleRect.Bottom + 1;
            var subHeight = inner.Bottom - subTop;
            if (subHeight >= 14)
            {
                var subRect = new Rectangle(inner.Left, subTop, inner.Width, subHeight);
                TextRenderer.DrawText(g, tile.Subtitle, smallFont, subRect, mutedColor,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
    }

    void DrawZoomHud(Graphics g, bool highContrast)
    {
        var pad = LogicalToDeviceUnits(10);
        var btnW = LogicalToDeviceUnits(26);
        var btnH = LogicalToDeviceUnits(24);
        var pctW = LogicalToDeviceUnits(42);
        var fitW = LogicalToDeviceUnits(44);
        var gap = LogicalToDeviceUnits(4);
        var innerPad = LogicalToDeviceUnits(4);
        var barW = innerPad * 2 + btnW + gap + pctW + gap + btnW + gap + fitW;
        var barH = btnH + innerPad * 2;
        var barX = ClientSize.Width - pad - barW;
        var barY = ClientSize.Height - pad - barH;
        if (_tiles.All(t => t.Physical)) barY = Math.Max(pad, barY - LogicalToDeviceUnits(32));

        _hudBarRect = new RectangleF(barX, barY, barW, barH);
        _hudMinusRect = new RectangleF(barX + innerPad, barY + innerPad, btnW, btnH);
        var pctRect = new RectangleF(_hudMinusRect.Right + gap, barY + innerPad, pctW, btnH);
        _hudPlusRect = new RectangleF(pctRect.Right + gap, barY + innerPad, btnW, btnH);
        _hudFitRect = new RectangleF(_hudPlusRect.Right + gap, barY + innerPad, fitW, btnH);

        using var barPath = RoundedPath(_hudBarRect, 8f);
        var barBg = highContrast ? SystemColors.Control : Color.FromArgb(228, 16, 26, 40);
        var barBorder = highContrast ? SystemColors.WindowFrame : ScreenBridgeTheme.Border;
        using (var bgBrush = new SolidBrush(barBg)) g.FillPath(bgBrush, barPath);
        using (var borderPen = new Pen(barBorder, 1f)) g.DrawPath(borderPen, barPath);

        using var hudFont = new Font(Font.FontFamily, Math.Clamp(Font.Size - 1f, 8f, 9f), FontStyle.Bold);
        var ink = highContrast ? SystemColors.ControlText : ScreenBridgeTheme.Ink;
        var muted = highContrast ? SystemColors.GrayText : ScreenBridgeTheme.SecondaryInk;

        void DrawHudBtn(RectangleF rect, string label, int id)
        {
            var hovered = _hoveredHudButton == id;
            using var p = RoundedPath(rect, 5f);
            var fill = hovered
                ? (highContrast ? SystemColors.Highlight : ScreenBridgeTheme.ButtonHover)
                : (highContrast ? SystemColors.ButtonFace : ScreenBridgeTheme.ButtonSurface);
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            TextRenderer.DrawText(g, label, hudFont, Rectangle.Round(rect),
                hovered && highContrast ? SystemColors.HighlightText : ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        DrawHudBtn(_hudMinusRect, "−", 0);
        TextRenderer.DrawText(g, $"{ZoomPercent}%", hudFont, Rectangle.Round(pctRect), muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        DrawHudBtn(_hudPlusRect, "+", 1);
        DrawHudBtn(_hudFitRect, Text("适配", "Fit"), 2);
    }

    static GraphicsPath RoundedPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        if (d <= 1f) { path.AddRectangle(bounds); return path; }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

static class DisplayIdentifyOverlay
{
    static readonly List<Form> ActiveOverlays = [];
    static System.Windows.Forms.Timer? _closeTimer;

    internal static void Show(IReadOnlyList<(Rectangle Bounds, string Number, string Title, string Subtitle)> displays)
    {
        DismissAll();
        if (displays.Count == 0) return;

        foreach (var item in displays)
        {
            var w = Math.Clamp(item.Bounds.Width / 4, 240, 420);
            var h = Math.Clamp(item.Bounds.Height / 4, 150, 240);
            var targetRect = new Rectangle(
                item.Bounds.X + (item.Bounds.Width - w) / 2,
                item.Bounds.Y + (item.Bounds.Height - h) / 2,
                w,
                h);
            var overlay = new IdentifyBadgeForm(item.Number, item.Title, item.Subtitle);
            overlay.Show();
            WindowsDisplay.MoveOverlayToPhysicalBounds(overlay.Handle, targetRect);
            ActiveOverlays.Add(overlay);
        }

        _closeTimer = new System.Windows.Forms.Timer { Interval = 2600 };
        _closeTimer.Tick += (_, _) => DismissAll();
        _closeTimer.Start();
    }

    internal static void DismissAll()
    {
        if (_closeTimer is not null)
        {
            _closeTimer.Stop();
            _closeTimer.Dispose();
            _closeTimer = null;
        }
        foreach (var form in ActiveOverlays.ToArray())
        {
            try
            {
                if (!form.IsDisposed) form.Close();
                form.Dispose();
            }
            catch { }
        }
        ActiveOverlays.Clear();
    }

    sealed class IdentifyBadgeForm : Form
    {
        readonly string _number;
        readonly string _title;
        readonly string _subtitle;

        internal IdentifyBadgeForm(string number, string title, string subtitle)
        {
            _number = number;
            _title = title;
            _subtitle = subtitle;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = ScreenBridgeTheme.Panel;
            ForeColor = ScreenBridgeTheme.Ink;
            Opacity = 0.94;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                const int wsExTopMost = 0x00000008;
                const int wsExToolWindow = 0x00000080;
                const int wsExNoActivate = 0x08000000;
                cp.ExStyle |= wsExTopMost | wsExToolWindow | wsExNoActivate;
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using var bg = new SolidBrush(ScreenBridgeTheme.Panel);
            g.FillRectangle(bg, ClientRectangle);
            using var pen = new Pen(ScreenBridgeTheme.Accent, 3f);
            g.DrawRectangle(pen, 2, 2, Math.Max(1, Width - 4), Math.Max(1, Height - 4));

            using var numFont = new Font("Segoe UI", Math.Clamp(Height * 0.42f, 36f, 88f), FontStyle.Bold, GraphicsUnit.Pixel);
            using var titleFont = new Font("Segoe UI", Math.Clamp(Height * 0.11f, 14f, 22f), FontStyle.Bold, GraphicsUnit.Pixel);
            using var subFont = new Font("Segoe UI", Math.Clamp(Height * 0.085f, 12f, 17f), FontStyle.Regular, GraphicsUnit.Pixel);

            var numRect = new Rectangle(12, 10, Width - 24, (int)(Height * 0.52));
            TextRenderer.DrawText(g, _number, numFont, numRect, ScreenBridgeTheme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            var titleRect = new Rectangle(14, numRect.Bottom + 2, Width - 28, 26);
            TextRenderer.DrawText(g, _title, titleFont, titleRect, ScreenBridgeTheme.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            var subRect = new Rectangle(14, titleRect.Bottom + 2, Width - 28, Math.Max(18, Height - titleRect.Bottom - 12));
            TextRenderer.DrawText(g, _subtitle, subFont, subRect, ScreenBridgeTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
        }
    }
}
