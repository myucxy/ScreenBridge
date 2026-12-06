namespace ScreenBridge;

static class ScreenBridgeTheme
{
    internal static readonly Color Background=Color.FromArgb(10,20,37);
    internal static readonly Color Sidebar=Color.FromArgb(12,23,40);
    internal static readonly Color Panel=Color.FromArgb(16,30,50);
    internal static readonly Color PanelRaised=Color.FromArgb(26,45,69);
    internal static readonly Color HeaderGlow=Color.FromArgb(34,73,88);
    internal static readonly Color HeaderDeep=Color.FromArgb(19,33,54);
    internal static readonly Color HeaderBorder=Color.FromArgb(42,66,91);
    internal static readonly Color Border=Color.FromArgb(44,66,92);
    internal static readonly Color SubtleDivider=Color.FromArgb(32,50,72);
    internal static readonly Color InputSurface=Color.FromArgb(22,39,62);
    internal static readonly Color ButtonSurface=Color.FromArgb(25,44,68);
    internal static readonly Color SelectedSurface=Color.FromArgb(20,52,68);
    internal static readonly Color ButtonHover=Color.FromArgb(34,58,86);
    internal static readonly Color ButtonPress=Color.FromArgb(19,34,54);
    internal static readonly Color DisabledSurface=Color.FromArgb(21,35,55);
    internal static readonly Color DisabledBorder=Color.FromArgb(36,54,76);
    internal static readonly Color DisabledInk=Color.FromArgb(120,142,170);
    internal static readonly Color DangerSurface=Color.FromArgb(56,25,35);
    internal static readonly Color DangerHover=Color.FromArgb(76,32,45);
    internal static readonly Color DangerPress=Color.FromArgb(44,19,27);
    internal static readonly Color DangerBorder=Color.FromArgb(148,68,84);
    internal static readonly Color DangerInk=Color.FromArgb(255,198,208);
    internal static readonly Color PrimaryInk=Color.FromArgb(10,40,40);
    internal static readonly Color AccentHover=Color.FromArgb(162,244,228);
    internal static readonly Color AccentPress=Color.FromArgb(95,212,191);
    internal static readonly Color DisabledPrimary=Color.FromArgb(31,62,73);
    internal static readonly Color Ink=Color.FromArgb(238,245,255);
    internal static readonly Color SecondaryInk=Color.FromArgb(202,218,238);
    internal static readonly Color Muted=Color.FromArgb(164,185,211);
    internal static readonly Color Accent=Color.FromArgb(118,234,212);
    internal static readonly Color Warning=Color.FromArgb(255,207,158);
    internal static readonly Color LiveInk=Color.FromArgb(160,241,220);
    internal static readonly Color LiveFill=Color.FromArgb(22,64,63);
    internal static readonly Color NeutralFill=Color.FromArgb(35,53,75);
    internal static readonly Color TagFill=Color.FromArgb(27,61,70);
    internal static readonly Color TagInk=Color.FromArgb(164,242,227);
    internal static readonly Color DetailFill=Color.FromArgb(13,26,44);
    internal static readonly Color DetailBorder=Color.FromArgb(42,64,88);

    static bool InsideRoundedCard(Control control)
    {
        for(var parent=control.Parent;parent is not null;parent=parent.Parent)
            if(parent is RoundedCard)return true;
        return false;
    }

    internal static void Apply(Control control, Button primary)
    {
        if(SystemInformation.HighContrast)return;
        control.ForeColor=Ink;
        if(control is RoundedCard)
            control.BackColor=Color.Transparent;
        else if(InsideRoundedCard(control)&&control is System.Windows.Forms.Panel or Label or CheckBox or PictureBox)
            control.BackColor=Color.Transparent;
        else if(control.BackColor!=Color.Transparent)
            control.BackColor=Background;
        switch(control)
        {
            case RoundedButton rounded:
                rounded.Primary=rounded==primary;
                rounded.FlatStyle=FlatStyle.Flat;
                rounded.FlatAppearance.BorderSize=0;
                rounded.FlatAppearance.MouseOverBackColor=Color.Transparent;
                rounded.FlatAppearance.MouseDownBackColor=Color.Transparent;
                rounded.UseVisualStyleBackColor=false;
                rounded.BackColor=Color.Transparent;
                rounded.Padding=new Padding(12,5,12,5);
                break;
            case Button button:
                button.FlatStyle=FlatStyle.Flat;
                button.UseVisualStyleBackColor=false;
                button.FlatAppearance.BorderColor=button==primary?Accent:Border;
                button.BackColor=button==primary?Accent:Panel;
                button.ForeColor=button==primary?Background:Ink;
                button.Padding=new Padding(12,5,12,5);
                break;
            case TextBox text:
                text.BorderStyle=BorderStyle.FixedSingle;
                text.BackColor=InputSurface;
                text.ForeColor=Ink;
                break;
            case ComboBox combo:
                combo.FlatStyle=FlatStyle.Flat;
                combo.BackColor=InputSurface;
                combo.ForeColor=Ink;
                break;
            case CheckBox check:
                check.FlatStyle=FlatStyle.Flat;
                check.UseVisualStyleBackColor=false;
                break;
            case DataGridView grid:
                grid.EnableHeadersVisualStyles=false;
                grid.BackgroundColor=Panel;
                grid.GridColor=Border;
                grid.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;
                grid.ColumnHeadersDefaultCellStyle=new DataGridViewCellStyle{BackColor=Panel,ForeColor=Muted,SelectionBackColor=Panel,SelectionForeColor=Muted};
                grid.DefaultCellStyle=new DataGridViewCellStyle{BackColor=Background,ForeColor=Ink,SelectionBackColor=Border,SelectionForeColor=Ink};
                grid.AlternatingRowsDefaultCellStyle.BackColor=Panel;
                break;
        }
        foreach(Control child in control.Controls)Apply(child,primary);
    }

    sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Panel;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => ButtonHover;
        public override Color MenuItemSelectedGradientBegin => ButtonHover;
        public override Color MenuItemSelectedGradientEnd => ButtonHover;
        public override Color ImageMarginGradientBegin => Panel;
        public override Color ImageMarginGradientMiddle => Panel;
        public override Color ImageMarginGradientEnd => Panel;
        public override Color SeparatorDark => SubtleDivider;
        public override Color SeparatorLight => SubtleDivider;
    }

    sealed class DarkMenuRenderer() : ToolStripProfessionalRenderer(new DarkMenuColorTable())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!SystemInformation.HighContrast && e.Item is ToolStripMenuItem item)
                e.TextColor = !item.Enabled ? DisabledInk : item.Tag as string == "Danger" ? DangerInk : Ink;
            base.OnRenderItemText(e);
        }
    }

    static readonly DarkMenuRenderer MenuRenderer = new();

    internal static void Apply(ContextMenuStrip menu)
    {
        if (SystemInformation.HighContrast) return;
        menu.Renderer = MenuRenderer;
        menu.BackColor = Panel;
        menu.ForeColor = Ink;
        menu.ShowImageMargin = false;
    }
}
