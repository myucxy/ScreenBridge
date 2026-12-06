using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace ScreenBridge;

// Custom GDI+ rounded surfaces with exact ancestor-surface backdrop inheritance
// so rounded corners never expose mismatched solid rectangles over gradients or panels.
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

    internal static void PaintBackdrop(Control control,Graphics graphic)
    {
        if(SystemInformation.HighContrast)return;
        var dx=control.Left;
        var dy=control.Top;
        for(var ancestor=control.Parent;ancestor is not null;ancestor=ancestor.Parent)
        {
            if(ancestor is RoundedCard card&&card.Width>=2&&card.Height>=2)
            {
                var offset=control.IsHandleCreated&&card.IsHandleCreated
                    ?card.PointToClient(control.PointToScreen(Point.Empty))
                    :new Point(dx,dy);
                var state=graphic.Save();
                try
                {
                    graphic.TranslateTransform(-offset.X,-offset.Y);
                    card.PaintSurface(graphic);
                }
                finally { graphic.Restore(state); }
                return;
            }
            if(ancestor.BackColor!=Color.Transparent&&ancestor.BackColor.A==255)
            {
                using var solid=new SolidBrush(ancestor.BackColor);
                graphic.FillRectangle(solid,control.ClientRectangle);
                return;
            }
            dx+=ancestor.Left;
            dy+=ancestor.Top;
        }
        using var fallback=new SolidBrush(ScreenBridgeTheme.Background);
        graphic.FillRectangle(fallback,control.ClientRectangle);
    }

    internal static void Paint(Graphics graphic,Rectangle bounds,float radius,Brush fill,Color outline,float strokeWidth=1f)
    {
        if(bounds.Width<2||bounds.Height<2)return;
        var drawOutline=!outline.IsEmpty&&(fill is not SolidBrush solid||solid.Color!=outline);
        var stroke=Math.Max(1f,strokeWidth);
        var inset=drawOutline?stroke/2f:0f;
        var shape=new RectangleF(bounds.Left+inset,bounds.Top+inset,bounds.Width-2*inset,bounds.Height-2*inset);
        using var path=Create(shape,radius);
        var originalSmoothing=graphic.SmoothingMode;
        var originalOffset=graphic.PixelOffsetMode;
        graphic.SmoothingMode=SmoothingMode.AntiAlias;
        graphic.PixelOffsetMode=PixelOffsetMode.HighQuality;
        try
        {
            if(fill is not SolidBrush { Color.A: 0 })graphic.FillPath(fill,path);
            if(drawOutline)
            {
                using var pen=new Pen(outline,stroke);
                graphic.DrawPath(pen,path);
            }
        }
        finally
        {
            graphic.SmoothingMode=originalSmoothing;
            graphic.PixelOffsetMode=originalOffset;
        }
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
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)BackColor=Color.Transparent;
    }

    internal void PaintSurface(Graphics graphic)
    {
        if(Width<2||Height<2)return;
        using Brush fill=HighlightColor.IsEmpty?new SolidBrush(SurfaceColor):
            new LinearGradientBrush(ClientRectangle,SurfaceColor,HighlightColor,335f);
        using var clipPath=RoundedGeometry.Create(new RectangleF(0.5f,0.5f,Width-1f,Height-1f),LogicalToDeviceUnits(CornerRadius));
        var state=graphic.Save();
        try
        {
            graphic.SetClip(clipPath,CombineMode.Intersect);
            graphic.FillRectangle(fill,ClientRectangle);
        }
        finally { graphic.Restore(state); }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if(!HighlightColor.IsEmpty&&!SystemInformation.HighContrast)Invalidate(invalidateChildren:true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast)
        {
            base.OnPaintBackground(e);
            return;
        }
        if(Width<2||Height<2)return;
        RoundedGeometry.PaintBackdrop(this,e.Graphics);
        using Brush fill=HighlightColor.IsEmpty?new SolidBrush(SurfaceColor):
            new LinearGradientBrush(ClientRectangle,SurfaceColor,HighlightColor,335f);
        RoundedGeometry.Paint(e.Graphics,ClientRectangle,LogicalToDeviceUnits(CornerRadius),fill,OutlineColor,WindowChrome.DpiStroke(DeviceDpi));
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

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if(!SystemInformation.HighContrast)Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if(SystemInformation.HighContrast)
        {
            base.OnPaintBackground(e);
            return;
        }
        RoundedGeometry.PaintBackdrop(this,e.Graphics);
        using var fill=new SolidBrush(FillColor);
        RoundedGeometry.Paint(e.Graphics,ClientRectangle,LogicalToDeviceUnits(CornerRadius),fill,OutlineColor,WindowChrome.DpiStroke(DeviceDpi));
    }
}

sealed class RoundedButton : Button
{
    bool _hovered;
    bool _pressed;
    bool _selected;
    bool _primary;
    bool _danger;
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
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Danger
    {
        get=>_danger;
        set { if(_danger!=value){_danger=value;Invalidate();} }
    }

    internal RoundedButton()
    {
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.SupportsTransparentBackColor,true);
        if(!SystemInformation.HighContrast)
        {
            FlatStyle=FlatStyle.Flat;
            FlatAppearance.BorderSize=0;
            FlatAppearance.MouseOverBackColor=Color.Transparent;
            FlatAppearance.MouseDownBackColor=Color.Transparent;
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
        if(SystemInformation.HighContrast){base.OnPaint(e);return;}
        var bounds=ClientRectangle;
        RoundedGeometry.PaintBackdrop(this,e.Graphics);

        var fill=Primary?ScreenBridgeTheme.Accent:
            Danger?ScreenBridgeTheme.DangerSurface:
            Selected?ScreenBridgeTheme.SelectedSurface:
            ScreenBridgeTheme.ButtonSurface;
        var outline=Primary?ScreenBridgeTheme.Accent:
            Danger?ScreenBridgeTheme.DangerBorder:
            Selected?ScreenBridgeTheme.Accent:
            ScreenBridgeTheme.Border;
        var ink=Primary?ScreenBridgeTheme.PrimaryInk:
            Danger?ScreenBridgeTheme.DangerInk:
            ScreenBridgeTheme.Ink;

        if(!Enabled)
        {
            fill=Primary?ScreenBridgeTheme.DisabledPrimary:ScreenBridgeTheme.DisabledSurface;
            outline=ScreenBridgeTheme.DisabledBorder;
            ink=ScreenBridgeTheme.DisabledInk;
        }
        else if(_pressed)
        {
            fill=Primary?ScreenBridgeTheme.AccentPress:
                Danger?ScreenBridgeTheme.DangerPress:
                ScreenBridgeTheme.ButtonPress;
        }
        else if(_hovered)
        {
            fill=Primary?ScreenBridgeTheme.AccentHover:
                Danger?ScreenBridgeTheme.DangerHover:
                ScreenBridgeTheme.ButtonHover;
        }

        var stroke=WindowChrome.DpiStroke(DeviceDpi);
        using var brush=new SolidBrush(fill);
        RoundedGeometry.Paint(e.Graphics,bounds,LogicalToDeviceUnits(8),brush,outline,stroke);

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
            RoundedGeometry.Paint(e.Graphics,bounds,LogicalToDeviceUnits(5),clear,Primary?ScreenBridgeTheme.PrimaryInk:Danger?ScreenBridgeTheme.DangerInk:ScreenBridgeTheme.Accent,stroke);
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        if(SystemInformation.HighContrast)return base.GetPreferredSize(proposedSize);
        var flags=TextFormatFlags.SingleLine;
        if(!UseMnemonic)flags|=TextFormatFlags.NoPrefix;
        else if(!ShowKeyboardCues)flags|=TextFormatFlags.HidePrefix;
        var textSize=TextRenderer.MeasureText(Text,Font,Size.Empty,flags);
        var width=textSize.Width+Padding.Horizontal+LogicalToDeviceUnits(4);
        var height=textSize.Height+Padding.Vertical+LogicalToDeviceUnits(4);
        return new Size(Math.Max(width,MinimumSize.Width),Math.Max(height,MinimumSize.Height));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);_hovered=true;Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);_hovered=_pressed=false;Invalidate();}
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left){_pressed=true;Invalidate();}}
    protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);_pressed=false;Invalidate();}
    protected override void OnKeyDown(KeyEventArgs e){base.OnKeyDown(e);if(e.KeyCode==Keys.Space){_pressed=true;Invalidate();}}
    protected override void OnKeyUp(KeyEventArgs e){base.OnKeyUp(e);if(e.KeyCode==Keys.Space){_pressed=false;Invalidate();}}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);_pressed=false;Invalidate();}
    protected override void OnLocationChanged(EventArgs e){base.OnLocationChanged(e);if(!SystemInformation.HighContrast)Invalidate();}
    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);_hovered=_pressed=false;Invalidate();}
}

sealed class DarkComboBox : ComboBox
{
    const int WmPaint=0x000F;
    bool _hovered;

    internal DarkComboBox()
    {
        DropDownStyle=ComboBoxStyle.DropDownList;
        if(!SystemInformation.HighContrast)
        {
            FlatStyle=FlatStyle.Flat;
            DrawMode=DrawMode.OwnerDrawFixed;
            BackColor=ScreenBridgeTheme.InputSurface;
            ForeColor=ScreenBridgeTheme.Ink;
        }
    }

    int DropdownButtonWidth => Math.Min(LogicalToDeviceUnits(22),Math.Max(1,Width/3));

    void UpdateItemHeight()
    {
        if(SystemInformation.HighContrast||DrawMode!=DrawMode.OwnerDrawFixed)return;
        var textHeight=TextRenderer.MeasureText("Ag",Font).Height;
        var target=Math.Max(LogicalToDeviceUnits(22),textHeight+LogicalToDeviceUnits(6));
        if(ItemHeight!=target)
        {
            ItemHeight=target;
            Parent?.PerformLayout();
            Parent?.Parent?.PerformLayout();
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var baseSize=base.GetPreferredSize(proposedSize);
        if(SystemInformation.HighContrast||DrawMode!=DrawMode.OwnerDrawFixed)return baseSize;
        var textHeight=TextRenderer.MeasureText("Ag",Font).Height;
        var itemHeight=Math.Max(ItemHeight,Math.Max(LogicalToDeviceUnits(22),textHeight+LogicalToDeviceUnits(6)));
        var minHeight=itemHeight+LogicalToDeviceUnits(6);
        return new Size(baseSize.Width,Math.Max(baseSize.Height,minHeight));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateItemHeight();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        UpdateItemHeight();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateItemHeight();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        var inEdit=(e.State&DrawItemState.ComboBoxEdit)!=0;
        var selected=(e.State&DrawItemState.Selected)!=0&&!inEdit;
        if(SystemInformation.HighContrast)
        {
            var hcBg=selected?SystemColors.Highlight:SystemColors.Window;
            var hcFg=!Enabled?SystemColors.GrayText:selected?SystemColors.HighlightText:SystemColors.WindowText;
            using var hcBrush=new SolidBrush(hcBg);
            e.Graphics.FillRectangle(hcBrush,e.Bounds);
            if(e.Index>=0&&e.Index<Items.Count)
            {
                var hcText=GetItemText(Items[e.Index])??"";
                TextRenderer.DrawText(e.Graphics,hcText,e.Font??Font,e.Bounds,hcFg,
                    TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
            }
            if(selected)e.DrawFocusRectangle();
            return;
        }
        var bg=!Enabled?ScreenBridgeTheme.DisabledSurface:
            selected?Color.FromArgb(30,72,92):ScreenBridgeTheme.InputSurface;
        var fg=Enabled?ScreenBridgeTheme.Ink:ScreenBridgeTheme.DisabledInk;
        using var brush=new SolidBrush(bg);
        e.Graphics.FillRectangle(brush,e.Bounds);
        if(selected)
        {
            var barWidth=Math.Max(2,LogicalToDeviceUnits(3));
            using var accentBrush=new SolidBrush(ScreenBridgeTheme.Accent);
            e.Graphics.FillRectangle(accentBrush,e.Bounds.Left,e.Bounds.Top,barWidth,e.Bounds.Height);
        }
        if(e.Index>=0&&e.Index<Items.Count)
        {
            var text=GetItemText(Items[e.Index])??"";
            var leftPad=LogicalToDeviceUnits(selected?9:6);
            var rightReserve=inEdit?Math.Max(LogicalToDeviceUnits(6),DropdownButtonWidth-LogicalToDeviceUnits(16)+LogicalToDeviceUnits(6)):LogicalToDeviceUnits(6);
            var textRect=new Rectangle(e.Bounds.Left+leftPad,e.Bounds.Top,
                Math.Max(0,e.Bounds.Width-leftPad-rightReserve),e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics,text,e.Font??Font,textRect,fg,
                TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if(m.Msg!=WmPaint||SystemInformation.HighContrast||Width<6||Height<6)return;
        using var graphic=Graphics.FromHwnd(Handle);
        var surface=Enabled?ScreenBridgeTheme.InputSurface:ScreenBridgeTheme.DisabledSurface;
        var borderColor=!Enabled?ScreenBridgeTheme.DisabledBorder:
            Focused||DroppedDown?ScreenBridgeTheme.Accent:
            _hovered?ScreenBridgeTheme.SecondaryInk:ScreenBridgeTheme.Border;
        var borderWidth=WindowChrome.DpiStroke(DeviceDpi);
        var inset=(int)Math.Ceiling(borderWidth);
        var buttonWidth=DropdownButtonWidth;
        var buttonRect=new Rectangle(Width-buttonWidth-inset,inset,buttonWidth,Math.Max(1,Height-2*inset));
        var coverWidth=Math.Max(2f,LogicalToDeviceUnits(3));
        // Overpaint Win32 default white inner frame & dropdown button chrome.
        using(var coverPen=new Pen(surface,coverWidth))
            graphic.DrawRectangle(coverPen,inset,inset,Math.Max(1,Width-2*inset-1),Math.Max(1,Height-2*inset-1));
        using(var btnBrush=new SolidBrush(Enabled?ScreenBridgeTheme.ButtonSurface:ScreenBridgeTheme.DisabledSurface))
            graphic.FillRectangle(btnBrush,buttonRect);
        using(var sepPen=new Pen(Enabled?ScreenBridgeTheme.SubtleDivider:ScreenBridgeTheme.DisabledBorder,borderWidth))
            graphic.DrawLine(sepPen,buttonRect.Left,inset+1,buttonRect.Left,Math.Max(inset+1,Height-inset-2));
        // Crisp anti-aliased chevron inside the dropdown button area.
        var saved=graphic.Save();
        graphic.SmoothingMode=SmoothingMode.AntiAlias;
        var cx=buttonRect.Left+buttonRect.Width/2f;
        var cy=buttonRect.Top+buttonRect.Height/2f;
        var half=LogicalToDeviceUnits(4);
        var stroke=Math.Max(1.5f,DeviceDpi/96f*1.5f);
        using(var arrowPen=new Pen(Enabled?ScreenBridgeTheme.SecondaryInk:ScreenBridgeTheme.DisabledInk,stroke)
            { StartCap=LineCap.Round, EndCap=LineCap.Round, LineJoin=LineJoin.Round })
        {
            graphic.DrawLines(arrowPen,[new PointF(cx-half,cy-half*0.4f),new PointF(cx,cy+half*0.5f),new PointF(cx+half,cy-half*0.4f)]);
        }
        graphic.Restore(saved);
        using var borderPen=new Pen(borderColor,borderWidth);
        var bHalf=borderWidth/2f;
        graphic.DrawRectangle(borderPen,bHalf,bHalf,Math.Max(1f,Width-borderWidth),Math.Max(1f,Height-borderWidth));
    }

    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);_hovered=true;Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);_hovered=false;Invalidate();}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override void OnDropDown(EventArgs e){base.OnDropDown(e);Invalidate();}
    protected override void OnDropDownClosed(EventArgs e){base.OnDropDownClosed(e);Invalidate();}
    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);_hovered=false;Invalidate();}
}
