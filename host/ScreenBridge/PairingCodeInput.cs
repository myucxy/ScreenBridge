using System.ComponentModel;

namespace ScreenBridge;

sealed class PairingCodeInput : Panel
{
    readonly DigitEditor editor=new() { Name="ReceiverCode", MaxLength=6, BorderStyle=BorderStyle.None, Dock=DockStyle.Fill };
    readonly DigitCells cells;

    internal PairingCodeInput(string label)
    {
        Name="PairingCodeCells";
        Height=52;
        TabStop=false;
        editor.AccessibleName=label;
        cells=new DigitCells(editor) { Dock=DockStyle.Fill,TabStop=false,AccessibleRole=AccessibleRole.None };
        Controls.Add(editor);
        Controls.Add(cells);
        cells.BringToFront();
        editor.VisualChanged+=(_,_)=>cells.Invalidate();
        editor.TextChanged+=(_,_)=>{ Error=false;CodeChanged?.Invoke(this,EventArgs.Empty); };
    }

    internal event EventHandler? CodeChanged;
    internal string Code=>editor.Text;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Error { get=>cells.Error; set { cells.Error=value;cells.Invalidate(); } }
    internal void Clear()=>editor.Clear();
    internal void FocusEditor()=>editor.Focus();

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ResizeCells();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        ResizeCells();
    }

    void ResizeCells()=>Height=Math.Max(LogicalToDeviceUnits(52),Font.Height*2+LogicalToDeviceUnits(8));

    internal static string? NormalizePaste(string text)
    {
        var digits=string.Concat(text.Where(c=>!char.IsWhiteSpace(c)));
        return digits.Length==6&&digits.All(char.IsAsciiDigit)?digits:null;
    }

    sealed class DigitEditor : TextBox
    {
        internal event EventHandler? VisualChanged;

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if(!char.IsControl(e.KeyChar)&&!char.IsAsciiDigit(e.KeyChar))e.Handled=true;
            base.OnKeyPress(e);
        }

        protected override void WndProc(ref Message m)
        {
            if(m.Msg==0x0302) // WM_PASTE, including keyboard shortcuts and the native edit menu.
            {
                try
                {
                    if(NormalizePaste(Clipboard.GetText()) is { } digits)
                    {
                        Text=digits;
                        Select(TextLength,0);
                    }
                }
                catch(System.Runtime.InteropServices.ExternalException) { }
            }
            else base.WndProc(ref m);
            if(m.Msg is 0x0007 or 0x0008 or 0x00b1 or 0x0100 or 0x0101 or 0x0102 or 0x0300 or 0x0302 or 0x0303 or 0x0304)
                VisualChanged?.Invoke(this,EventArgs.Empty);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            if(TextLength>6||Text.Any(c=>!char.IsAsciiDigit(c)))
            {
                var caret=SelectionStart;
                Text=string.Concat(Text.Where(char.IsAsciiDigit).Take(6));
                Select(Math.Min(caret,TextLength),0);
                return;
            }
            base.OnTextChanged(e);
            VisualChanged?.Invoke(this,EventArgs.Empty);
        }
    }

    sealed class DigitCells : Control
    {
        readonly DigitEditor editor;
        readonly ContextMenuStrip menu=new();
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal bool Error { get; set; }

        internal DigitCells(DigitEditor editor)
        {
            this.editor=editor;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
            SetStyle(ControlStyles.Selectable,false);
            menu.Items.Add(UiLanguage.Text("粘贴六位码","Paste six-digit code"),null,(_,_)=>{editor.Focus();editor.Paste();});
            menu.Items.Add(UiLanguage.Text("全选","Select all"),null,(_,_)=>{editor.Focus();editor.SelectAll();});
            ScreenBridgeTheme.Apply(menu);
            ContextMenuStrip=menu;
        }

        Rectangle Cell(int index)
        {
            int gap=LogicalToDeviceUnits(7);
            int width=Math.Min(LogicalToDeviceUnits(47),Math.Max(1,(Width-5*gap)/6));
            return new Rectangle(index*(width+gap),0,width,Height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if(e.Button!=MouseButtons.Left)return;
            editor.Focus();
            int index=Math.Clamp(e.X/Math.Max(1,Cell(1).X),0,5);
            bool onDigit=Cell(index).Contains(e.Location)&&index<editor.TextLength;
            editor.Select(Math.Min(onDigit?index:index+1,editor.TextLength),onDigit?1:0);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            bool contrast=SystemInformation.HighContrast;
            if(contrast)e.Graphics.Clear(SystemColors.Window);
            else RoundedGeometry.PaintBackdrop(this,e.Graphics);
            using var font=new Font(Font.FontFamily,Font.SizeInPoints*1.55f,FontStyle.Bold);
            for(int index=0;index<6;index++)
            {
                var box=Cell(index);
                bool selected=editor.Focused&&index>=editor.SelectionStart&&index<editor.SelectionStart+editor.SelectionLength;
                bool active=editor.Focused&&editor.SelectionLength==0&&index==Math.Min(5,editor.SelectionStart);
                Color outline=contrast?(active||selected?SystemColors.Highlight:SystemColors.WindowText):
                    Error?ScreenBridgeTheme.Warning:active||selected?ScreenBridgeTheme.Accent:ScreenBridgeTheme.Border;
                Color surface=contrast?(selected?SystemColors.Highlight:SystemColors.Window):
                    selected?ScreenBridgeTheme.SelectedSurface:ScreenBridgeTheme.InputSurface;
                using var fill=new SolidBrush(surface);
                RoundedGeometry.Paint(e.Graphics,box,LogicalToDeviceUnits(9),fill,outline,active||selected?2f:1f);
                if(index<editor.TextLength)
                    TextRenderer.DrawText(e.Graphics,editor.Text[index].ToString(),font,box,
                        contrast?(selected?SystemColors.HighlightText:SystemColors.WindowText):ScreenBridgeTheme.Ink,
                        TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
                if(active&&index>=editor.TextLength)
                {
                    using var pen=new Pen(outline);
                    int x=box.Left+box.Width/2;
                    e.Graphics.DrawLine(pen,x,box.Top+box.Height/3,x,box.Bottom-box.Height/3);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if(disposing)menu.Dispose();
            base.Dispose(disposing);
        }
    }
}
