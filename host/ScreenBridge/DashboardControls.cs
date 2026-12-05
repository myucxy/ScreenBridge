using System.Drawing.Drawing2D;

namespace ScreenBridge;

sealed class DisplayGrid : DataGridView
{
    internal event Action<OutputSelection>? DetailsRequested;

    protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e)
    {
        base.OnCellPainting(e);
        if(e.Handled||SystemInformation.HighContrast||e.RowIndex<0||e.ColumnIndex is not (3 or 4)||
            e.Graphics is not { } graphics||e.CellStyle is not { } style||e.FormattedValue is not string text||text.Length==0)return;

        var horizontal=LogicalToDeviceUnits(8);
        var height=LogicalToDeviceUnits(25);
        var font=style.Font??Font;
        var textInset=LogicalToDeviceUnits(4);
        var measured=TextRenderer.MeasureText(graphics,text,font).Width;
        var width=Math.Min(e.CellBounds.Width-2*horizontal,measured+2*textInset);
        if(width<=2*textInset||e.CellBounds.Height<height)return;
        var action=e.ColumnIndex==4;
        var wraps=!action&&measured>width-2*textInset&&e.CellBounds.Height>=LogicalToDeviceUnits(44);
        if(wraps)height=LogicalToDeviceUnits(40);
        var left=action?e.CellBounds.Left+(e.CellBounds.Width-width)/2:e.CellBounds.Left+horizontal;
        var badge=new Rectangle(left,e.CellBounds.Top+(e.CellBounds.Height-height)/2,width,height);
        var ink=style.ForeColor;
        var fill=action?ScreenBridgeTheme.ButtonSurface:
            ink==ScreenBridgeTheme.Accent?ScreenBridgeTheme.LiveFill:ScreenBridgeTheme.NeutralFill;
        var focus=Focused&&ShowFocusCues&&CurrentCellAddress==new Point(e.ColumnIndex,e.RowIndex);
        e.Paint(e.ClipBounds,DataGridViewPaintParts.Background|DataGridViewPaintParts.Border|DataGridViewPaintParts.SelectionBackground);
        using var brush=new SolidBrush(fill);
        RoundedGeometry.Paint(graphics,badge,LogicalToDeviceUnits(6),brush,focus?ScreenBridgeTheme.Accent:action?ScreenBridgeTheme.Border:Color.Empty);
        badge.Inflate(-textInset,0);
        var flags=TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix;
        flags|=wraps?TextFormatFlags.WordBreak:TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(graphics,text,font,badge,ink,flags);
        e.Handled=true;
    }

    internal void FitRows()
    {
        var count=Math.Min(6,Rows.Count);
        var height=ColumnHeadersHeight;
        for(var row=0;row<count;row++)height+=Rows[row].Height;
        Height=Math.Max(height,LogicalToDeviceUnits(36));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        RowTemplate.Height=LogicalToDeviceUnits(52);
        foreach(DataGridViewRow row in Rows)row.Height=RowTemplate.Height;
        FitRows();
    }

    protected override bool ProcessCmdKey(ref Message message,Keys keyData)
    {
        if(keyData==Keys.Enter&&CurrentCell is {ColumnIndex:4,OwningRow.Tag:OutputSelection choice})
        {
            DetailsRequested?.Invoke(choice);
            return true;
        }
        return base.ProcessCmdKey(ref message,keyData);
    }
}

// Keep the native checkbox's keyboard, focus and accessibility behavior.
sealed class PlanSwitch : CheckBox
{
    protected override void OnPaint(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast)
        {
            base.OnPaint(e);
            return;
        }
        var graphic=e.Graphics;
        using var background=new SolidBrush(ScreenBridgeTheme.Panel);
        graphic.FillRectangle(background,ClientRectangle);
        var trackWidth=LogicalToDeviceUnits(35);
        var trackHeight=LogicalToDeviceUnits(19);
        var track=new Rectangle(Width-trackWidth-1,(Height-trackHeight)/2,trackWidth,trackHeight);
        var foreground=Enabled?ForeColor:ScreenBridgeTheme.Muted;
        TextRenderer.DrawText(graphic,Text,Font,new Rectangle(0,0,Math.Max(0,track.Left-LogicalToDeviceUnits(8)),Height),
            foreground,TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
        var saved=graphic.Save();
        graphic.SmoothingMode=SmoothingMode.AntiAlias;
        using var path=new GraphicsPath();
        path.AddArc(track.Left,track.Top,track.Height,track.Height,90,180);
        path.AddArc(track.Right-track.Height,track.Top,track.Height,track.Height,270,180);
        path.CloseFigure();
        using var fill=new SolidBrush(Checked&&Enabled?Color.FromArgb(35,107,94):Color.FromArgb(41,59,82));
        using var border=new Pen(Checked&&Enabled?Color.FromArgb(101,205,181):Color.FromArgb(85,111,138));
        graphic.FillPath(fill,path);
        graphic.DrawPath(border,path);
        var margin=LogicalToDeviceUnits(4);
        var knob=track.Height-2*margin;
        using var accent=new SolidBrush(Checked&&Enabled?ScreenBridgeTheme.Accent:ScreenBridgeTheme.Muted);
        graphic.FillEllipse(accent,Checked?track.Right-knob-margin:track.Left+margin,track.Top+margin,knob,knob);
        graphic.Restore(saved);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(graphic,ClientRectangle,foreground,ScreenBridgeTheme.Panel);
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

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }
}
