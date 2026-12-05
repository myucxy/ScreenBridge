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
    internal static readonly Color Border=Color.FromArgb(41,61,85);
    internal static readonly Color ButtonSurface=Color.FromArgb(23,40,62);
    internal static readonly Color SelectedSurface=Color.FromArgb(20,44,59);
    internal static readonly Color ButtonHover=Color.FromArgb(32,52,77);
    internal static readonly Color ButtonPress=Color.FromArgb(18,32,51);
    internal static readonly Color PrimaryInk=Color.FromArgb(10,40,40);
    internal static readonly Color AccentHover=Color.FromArgb(162,244,228);
    internal static readonly Color AccentPress=Color.FromArgb(95,212,191);
    internal static readonly Color DisabledPrimary=Color.FromArgb(31,62,73);
    internal static readonly Color Ink=Color.FromArgb(238,245,255);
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

    internal static void Apply(Control control, Button primary)
    {
        if(SystemInformation.HighContrast)return;
        control.ForeColor=Ink;
        if(control.BackColor!=Color.Transparent)control.BackColor=Background;
        switch(control)
        {
            case RoundedButton rounded:
                rounded.Primary=rounded==primary;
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
                text.BackColor=Panel;
                break;
            case ComboBox combo:
                combo.FlatStyle=FlatStyle.Flat;
                combo.BackColor=Panel;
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
                grid.RowTemplate.Height=37;
                grid.ColumnHeadersHeight=36;
                break;
        }
        foreach(Control child in control.Controls)Apply(child,primary);
    }
}
