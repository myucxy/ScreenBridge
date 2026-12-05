using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace ScreenBridge;

// Based on agy's WinForms control draft. Transparent child controls reuse the parent's paint.
static class RoundedGeometry
{
    internal static GraphicsPath Create(RectangleF bounds,float radius)
    {
        var path=new GraphicsPath();
        if(bounds.Width<=0||bounds.Height<=0)return path;
        var diameter=Math.Clamp(2*radius,0,Math.Min(bounds.Width,bounds.Height));
        if(diameter<1)
        {
            path.AddRectangle(bounds);
            return path;
        }
        var arc=new RectangleF(bounds.X,bounds.Y,diameter,diameter);
        path.AddArc(arc,180,90);
        arc.X=bounds.Right-diameter;
        path.AddArc(arc,270,90);
        arc.Y=bounds.Bottom-diameter;
        path.AddArc(arc,0,90);
        arc.X=bounds.X;
        path.AddArc(arc,90,90);
        path.CloseFigure();
        return path;
    }

    internal static void Paint(Graphics graphic,Rectangle bounds,float radius,Brush fill,Color outline)
    {
        if(bounds.Width<2||bounds.Height<2)return;
        var shape=new RectangleF(bounds.Left+.5f,bounds.Top+.5f,bounds.Width-1,bounds.Height-1);
        using var path=Create(shape,radius);
        var original=graphic.SmoothingMode;
        graphic.SmoothingMode=SmoothingMode.AntiAlias;
        try
        {
            graphic.FillPath(fill,path);
            if(!outline.IsEmpty)
            {
                using var pen=new Pen(outline);
                graphic.DrawPath(pen,path);
            }
        }
        finally { graphic.SmoothingMode=original; }
    }
}

sealed class RoundedCard : TableLayoutPanel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal Color SurfaceColor { get; init; }=ScreenBridgeTheme.Panel;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal Color HighlightColor { get; init; }=Color.Empty;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal Color OutlineColor { get; init; }=ScreenBridgeTheme.Border;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal int CornerRadius { get; init; }=13;

    internal RoundedCard()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)BackColor=Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        if(SystemInformation.HighContrast||Width<2||Height<2)return;
        using Brush fill=HighlightColor.IsEmpty?new SolidBrush(SurfaceColor):
            new LinearGradientBrush(ClientRectangle,SurfaceColor,HighlightColor,335f);
        RoundedGeometry.Paint(e.Graphics,ClientRectangle,LogicalToDeviceUnits(CornerRadius),fill,OutlineColor);
    }
}

sealed class RoundedLabel : Label
{
    Color _fillColor=ScreenBridgeTheme.Panel;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal int CornerRadius { get; init; }=6;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] internal Color OutlineColor { get; init; }=Color.Empty;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color FillColor
    {
        get=>_fillColor;
        set { if(_fillColor!=value){_fillColor=value;Invalidate();} }
    }

    internal RoundedLabel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)BackColor=Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        if(SystemInformation.HighContrast)return;
        using var fill=new SolidBrush(FillColor);
        RoundedGeometry.Paint(e.Graphics,ClientRectangle,LogicalToDeviceUnits(CornerRadius),fill,OutlineColor);
    }
}

sealed class RoundedButton : Button
{
    bool _hovered;
    bool _pressed;
    bool _selected;
    bool _primary;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Primary
    {
        get=>_primary;
        set { if(_primary!=value){_primary=value;Invalidate();} }
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Selected
    {
        get=>_selected;
        set { if(_selected!=value){_selected=value;Invalidate();} }
    }

    internal RoundedButton()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)
        {
            BackColor=Color.Transparent;
            UseVisualStyleBackColor=false;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast){base.OnPaint(e);return;}
        var bounds=ClientRectangle;
        var fill=Primary?ScreenBridgeTheme.Accent:Selected?ScreenBridgeTheme.SelectedSurface:ScreenBridgeTheme.ButtonSurface;
        var outline=Primary?ScreenBridgeTheme.Accent:Selected?ScreenBridgeTheme.Accent:ScreenBridgeTheme.Border;
        var ink=Primary?ScreenBridgeTheme.PrimaryInk:ScreenBridgeTheme.Ink;
        if(!Enabled)
        {
            fill=Primary?ScreenBridgeTheme.DisabledPrimary:ScreenBridgeTheme.Panel;
            outline=ScreenBridgeTheme.Border;
            ink=ScreenBridgeTheme.Muted;
        }
        else if(_pressed)
        {
            fill=Primary?ScreenBridgeTheme.AccentPress:ScreenBridgeTheme.ButtonPress;
        }
        else if(_hovered)
        {
            fill=Primary?ScreenBridgeTheme.AccentHover:ScreenBridgeTheme.ButtonHover;
        }
        using var brush=new SolidBrush(fill);
        RoundedGeometry.Paint(e.Graphics,bounds,LogicalToDeviceUnits(8),brush,outline);

        var content=Rectangle.FromLTRB(bounds.Left+Padding.Left,bounds.Top+Padding.Top,bounds.Right-Padding.Right,bounds.Bottom-Padding.Bottom);
        var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis;
        flags|=TextAlign==ContentAlignment.MiddleLeft?TextFormatFlags.Left:TextFormatFlags.HorizontalCenter;
        if(!UseMnemonic)flags|=TextFormatFlags.NoPrefix;
        else if(!ShowKeyboardCues)flags|=TextFormatFlags.HidePrefix;
        if(content.Width>0&&content.Height>0)TextRenderer.DrawText(e.Graphics,Text,Font,content,ink,flags);
        if(Focused&&ShowFocusCues&&Enabled)
        {
            bounds.Inflate(-LogicalToDeviceUnits(3),-LogicalToDeviceUnits(3));
            using var clear=new SolidBrush(Color.Transparent);
            RoundedGeometry.Paint(e.Graphics,bounds,LogicalToDeviceUnits(5),clear,Primary?ScreenBridgeTheme.PrimaryInk:ScreenBridgeTheme.Accent);
        }
    }

    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);_hovered=true;Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);_hovered=_pressed=false;Invalidate();}
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left){_pressed=true;Invalidate();}}
    protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);_pressed=false;Invalidate();}
    protected override void OnKeyDown(KeyEventArgs e){base.OnKeyDown(e);if(e.KeyCode==Keys.Space){_pressed=true;Invalidate();}}
    protected override void OnKeyUp(KeyEventArgs e){base.OnKeyUp(e);if(e.KeyCode==Keys.Space){_pressed=false;Invalidate();}}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);_pressed=false;Invalidate();}
    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);_hovered=_pressed=false;Invalidate();}
}
