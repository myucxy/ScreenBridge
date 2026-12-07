using System.Drawing.Drawing2D;

namespace ScreenBridge;

sealed class DisplayGrid : DataGridView
{
    internal event Action<object>? DetailsRequested;

    internal DisplayGrid()
    {
        DoubleBuffered = true;
    }

    protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e)
    {
        base.OnCellPainting(e);
        var statusCol=ColumnCount-2;
        var actionCol=ColumnCount-1;
        if(e.Handled||SystemInformation.HighContrast||e.RowIndex<0||statusCol<0||(e.ColumnIndex!=statusCol&&e.ColumnIndex!=actionCol)||
            e.Graphics is not { } graphics||e.CellStyle is not { } style||e.FormattedValue is not string text||text.Length==0)return;

        var action=e.ColumnIndex==actionCol;
        var horizontal=action?LogicalToDeviceUnits(4):LogicalToDeviceUnits(8);
        var font=style.Font??Font;
        var textInset=LogicalToDeviceUnits(4);
        var measuredSize=TextRenderer.MeasureText(graphics,text,font);
        var measured=measuredSize.Width;
        var height=Math.Max(LogicalToDeviceUnits(25),measuredSize.Height+LogicalToDeviceUnits(6));
        var width=Math.Min(e.CellBounds.Width-2*horizontal,measured+2*textInset);
        if(width<=2*textInset||e.CellBounds.Height<height)return;
        var wraps=!action&&measured>width-2*textInset&&e.CellBounds.Height>=LogicalToDeviceUnits(44);
        if(wraps)height=Math.Min(e.CellBounds.Height-LogicalToDeviceUnits(6),Math.Max(LogicalToDeviceUnits(40),measuredSize.Height*2+LogicalToDeviceUnits(6)));
        var left=action?e.CellBounds.Left+(e.CellBounds.Width-width)/2:e.CellBounds.Left+horizontal;
        var badge=new Rectangle(left,e.CellBounds.Top+(e.CellBounds.Height-height)/2,width,height);
        var ink=style.ForeColor;
        var fill=action?ScreenBridgeTheme.ButtonSurface:
            ink==ScreenBridgeTheme.Warning?ScreenBridgeTheme.DangerSurface:
            ink==ScreenBridgeTheme.Accent?ScreenBridgeTheme.LiveFill:ScreenBridgeTheme.NeutralFill;
        var focus=Focused&&ShowFocusCues&&CurrentCellAddress==new Point(e.ColumnIndex,e.RowIndex);
        e.Paint(e.ClipBounds,DataGridViewPaintParts.Background|DataGridViewPaintParts.Border|DataGridViewPaintParts.SelectionBackground);
        using var brush=new SolidBrush(fill);
        RoundedGeometry.Paint(graphics,badge,LogicalToDeviceUnits(6),brush,focus?ScreenBridgeTheme.Accent:action?ScreenBridgeTheme.Border:Color.Empty,WindowChrome.DpiStroke(DeviceDpi));
        badge.Inflate(-textInset,0);
        var flags=TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix;
        flags|=wraps?TextFormatFlags.WordBreak:TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(graphics,text,font,badge,ink,flags);
        e.Handled=true;
    }

    internal void FitRows()
    {
        var count=Math.Min(8,Rows.Count);
        var height=ColumnHeadersHeight;
        for(var row=0;row<count;row++)height+=Rows[row].Height;
        var next=Math.Max(height,LogicalToDeviceUnits(36));
        if(Height!=next)Height=next;
    }

    internal void ApplyDpiMetrics()
    {
        RowTemplate.Height=LogicalToDeviceUnits(52);
        foreach(DataGridViewRow row in Rows)row.Height=RowTemplate.Height;
        ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        if(Columns.Count>=5)
        {
            Columns[0].MinimumWidth=LogicalToDeviceUnits(30);
            Columns[0].Width=LogicalToDeviceUnits(34);
            Columns[Columns.Count-1].MinimumWidth=LogicalToDeviceUnits(90);
        }
        FitRows();
    }

    void ThemeChildScrollbars()
    {
        WindowChrome.ApplyDarkScrollbars(this);
        foreach(var bar in Controls.OfType<ScrollBar>())
            if(bar.IsHandleCreated)WindowChrome.ApplyDarkScrollbars(bar);
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if(e.Control is ScrollBar bar)
        {
            bar.HandleCreated+=(_,_)=>WindowChrome.ApplyDarkScrollbars(bar);
            if(bar.IsHandleCreated)WindowChrome.ApplyDarkScrollbars(bar);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeChildScrollbars();
        ApplyDpiMetrics();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if(IsHandleCreated)ApplyDpiMetrics();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ThemeChildScrollbars();
        ApplyDpiMetrics();
    }

    protected override bool ProcessCmdKey(ref Message message,Keys keyData)
    {
        if(keyData==Keys.Enter&&CurrentCell is {ColumnIndex:var col,OwningRow.Tag:not null}&&col==ColumnCount-1)
        {
            DetailsRequested?.Invoke(CurrentCell.OwningRow.Tag);
            return true;
        }
        return base.ProcessCmdKey(ref message,keyData);
    }
}

// Keep the native checkbox's keyboard, focus and accessibility behavior.
sealed class PlanSwitch : CheckBox
{
    internal PlanSwitch()
    {
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)
        {
            BackColor=Color.Transparent;
            UseVisualStyleBackColor=false;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast)base.OnPaintBackground(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast)
        {
            base.OnPaint(e);
            return;
        }
        var graphic=e.Graphics;
        RoundedGeometry.PaintBackdrop(this,graphic);
        var stroke=WindowChrome.DpiStroke(DeviceDpi);
        var trackWidth=LogicalToDeviceUnits(36);
        var trackHeight=LogicalToDeviceUnits(20);
        var track=new Rectangle(Width-trackWidth-LogicalToDeviceUnits(2),(Height-trackHeight)/2,trackWidth,trackHeight);
        var foreground=Enabled?ForeColor:ScreenBridgeTheme.DisabledInk;
        TextRenderer.DrawText(graphic,Text,Font,new Rectangle(0,0,Math.Max(0,track.Left-LogicalToDeviceUnits(10)),Height),
            foreground,TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
        var saved=graphic.Save();
        graphic.SmoothingMode=SmoothingMode.AntiAlias;
        graphic.PixelOffsetMode=PixelOffsetMode.HighQuality;
        using var path=new GraphicsPath();
        path.AddArc(track.Left,track.Top,track.Height,track.Height,90,180);
        path.AddArc(track.Right-track.Height,track.Top,track.Height,track.Height,270,180);
        path.CloseFigure();
        using var fill=new SolidBrush(!Enabled?ScreenBridgeTheme.DisabledSurface:Checked?Color.FromArgb(35,107,94):Color.FromArgb(41,59,82));
        using var border=new Pen(!Enabled?ScreenBridgeTheme.DisabledBorder:Checked?Color.FromArgb(101,205,181):Color.FromArgb(74,98,124),stroke);
        graphic.FillPath(fill,path);
        graphic.DrawPath(border,path);
        var margin=LogicalToDeviceUnits(4);
        var knob=track.Height-2*margin;
        using var accent=new SolidBrush(Checked&&Enabled?ScreenBridgeTheme.Accent:Enabled?ScreenBridgeTheme.SecondaryInk:ScreenBridgeTheme.DisabledInk);
        graphic.FillEllipse(accent,Checked?track.Right-knob-margin:track.Left+margin,track.Top+margin,knob,knob);
        graphic.Restore(saved);
        if(Focused&&ShowFocusCues&&Enabled)
        {
            var ring=ClientRectangle;
            ring.Inflate(-LogicalToDeviceUnits(1),-LogicalToDeviceUnits(1));
            using var clear=new SolidBrush(Color.Transparent);
            RoundedGeometry.Paint(graphic,ring,LogicalToDeviceUnits(6),clear,ScreenBridgeTheme.Accent,stroke);
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        if(SystemInformation.HighContrast)return base.GetPreferredSize(proposedSize);
        var trackWidth=LogicalToDeviceUnits(36);
        var gap=LogicalToDeviceUnits(12);
        var available=proposedSize.Width>0&&proposedSize.Width<int.MaxValue/2
            ?Math.Max(LogicalToDeviceUnits(80),proposedSize.Width-trackWidth-gap)
            :Math.Max(LogicalToDeviceUnits(120),Width-trackWidth-gap);
        var measured=TextRenderer.MeasureText(Text,Font,new Size(available,int.MaxValue),
            TextFormatFlags.WordBreak|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
        var height=Math.Max(LogicalToDeviceUnits(28),measured.Height+LogicalToDeviceUnits(8));
        var width=proposedSize.Width>0&&proposedSize.Width<int.MaxValue/2?proposedSize.Width:measured.Width+trackWidth+gap;
        return new Size(width,height);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if(!SystemInformation.HighContrast)Invalidate();
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        base.OnCheckedChanged(e);
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }
}
