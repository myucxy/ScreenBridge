using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class DisplaySplitDialog : Form
{
    static readonly Size PreferredClient=new(970,610);
    static readonly Size MinimumWindow=new(640,570);
    static readonly int[] PlaybackRates=[0,30,45,60];
    const int CustomPreset=7;
    readonly DisplayInfo[] _displays;
    readonly Dictionary<string,DisplaySplitPlan> _plans=new(StringComparer.Ordinal);
    readonly Func<DisplaySplitPlan,Task<SplitPreview?>> _verify;
    readonly int _budgetKbps;
    readonly bool _canApply;
    readonly int _splitWidth,_splitHeight;
    readonly DarkComboBox _parent=new(){Name="SplitParent",Dock=DockStyle.Top,AutoSize=true};
    readonly DarkComboBox _preset=new(){Name="SplitPreset",Dock=DockStyle.Top,AutoSize=true};
    readonly DarkComboBox _fps=new(){Name="SplitPlaybackRate",Dock=DockStyle.Top,AutoSize=true};
    readonly TextBox _columns=new(){Name="SplitColumns",Dock=DockStyle.Top,MaxLength=32};
    readonly TextBox _rows=new(){Name="SplitRows",Dock=DockStyle.Top,MaxLength=32};
    readonly Label _columnPixels=Label("SplitColumnPixels");
    readonly Label _rowPixels=Label("SplitRowPixels");
    readonly Label _message=Label("SplitPreviewStatus");
    readonly SplitLayoutCanvas _canvas=new(){Name="SplitCanvas",Dock=DockStyle.Fill,Margin=new Padding(0,6,0,0)};
    readonly DataGridView _grid=new(){Name="SplitRegions",Dock=DockStyle.Fill,Margin=new Padding(0,6,0,0),
        AllowUserToAddRows=false,AllowUserToDeleteRows=false,AllowUserToResizeRows=false,RowHeadersVisible=false,
        MultiSelect=true,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,
        ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize,ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.None,
        BorderStyle=BorderStyle.None};
    readonly RoundedButton _merge=Button("MergeSplitRegions",T("合并区域","Merge regions"));
    readonly RoundedButton _split=Button("SeparateSplitRegion",T("拆开区域","Separate region"));
    readonly RoundedButton _save=Button("SaveSplitPlan",T("保存方案","Save plan"));
    readonly RoundedButton _apply=Button("ApplySplitPlan",T("使用此布局","Use this layout"));
    readonly RoundedButton _cancel=Button("CancelSplitPlan",T("取消","Cancel"));
    DisplaySplitPlan? _current;
    bool _binding,_saving,_columnsValid=true,_rowsValid=true,_compact;
    bool ValidWeights=>_columnsValid&&_rowsValid;

    internal DisplaySplitPlan[] Plans=>_plans.Values.OrderBy(plan=>plan.Connector,StringComparer.Ordinal).ToArray();
    internal DisplaySplitPlan? AppliedPlan{get;private set;}

    internal DisplaySplitDialog(string address,DisplayInfo[] displays,DisplaySplitPlan[] saved,int budgetKbps,bool remotePreview,
        Func<DisplaySplitPlan,Task<SplitPreview?>> verify,Font font,Icon icon,bool canApply=false,int splitWidth=1920,int splitHeight=1920)
    {
        _displays=displays;
        _verify=verify;
        _budgetKbps=budgetKbps;
        _canApply=canApply;
        _splitWidth=splitWidth;
        _splitHeight=splitHeight;
        foreach(var plan in saved.Where(plan=>plan is {Connector.Length:>0}))_plans.TryAdd(plan.Connector,plan);
        Name="DisplaySplitDialog";
        Text=UiLanguage.Text("显示拆分","Display split");
        Font=font;
        Icon=icon;
        StartPosition=FormStartPosition.CenterParent;
        ShowInTaskbar=MinimizeBox=MaximizeBox=false;
        AutoScaleDimensions=new SizeF(96,96);
        AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=PreferredClient;
        MinimumSize=MinimumWindow;
        _cancel.DialogResult=DialogResult.Cancel;
        CancelButton=_cancel;

        _preset.Items.AddRange([T("整屏","Full display"),T("左右 · 1:1","Side by side · 1:1"),
            T("左右 · 1:2","Side by side · 1:2"),T("左右 · 2:1","Side by side · 2:1"),
            T("上下 · 1:1","Stacked · 1:1"),T("上下 · 1:2","Stacked · 1:2"),T("九宫格","3 × 3 grid"),T("自定义","Custom")]);
        _fps.Items.AddRange([T("跟随物理屏","Match display"),"30 fps","45 fps","60 fps"]);
        foreach(var display in displays)
        {
            var connector=display.Connector=="primary"?T("主屏","Main display"):display.Connector;
            _parent.Items.Add($"{connector} · {display.Current.Width} × {display.Current.Height} · {display.Current.Rate:0.##} Hz");
        }

        var shell=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(16),ColumnCount=1,RowCount=4};
        shell.RowStyles.Add(new(SizeType.AutoSize));
        shell.RowStyles.Add(new(SizeType.AutoSize));
        shell.RowStyles.Add(new(SizeType.Percent,100));
        shell.RowStyles.Add(new(SizeType.AutoSize));
        shell.Controls.Add(BuildSettings(address),0,0);
        var weights=new RoundedCard{Dock=DockStyle.Fill,AutoSize=true,Padding=new Padding(12,9,12,9),Margin=new Padding(0,0,0,10),ColumnCount=2,RowCount=1};
        weights.ColumnStyles.Add(new(SizeType.Percent,50));
        weights.ColumnStyles.Add(new(SizeType.Percent,50));
        weights.Controls.Add(Field(T("列比例","Column ratio"),_columns,_columnPixels),0,0);
        weights.Controls.Add(Field(T("行比例","Row ratio"),_rows,_rowPixels),1,0);
        shell.Controls.Add(weights,0,1);

        var work=new TableLayoutPanel{Dock=DockStyle.Fill,Margin=Padding.Empty,ColumnCount=2,RowCount=2};
        work.ColumnStyles.Add(new(SizeType.Percent,44));
        work.ColumnStyles.Add(new(SizeType.Percent,56));
        work.RowStyles.Add(new(SizeType.Percent,100));
        work.RowStyles.Add(new(SizeType.Absolute,0));
        var preview=BuildPreview();
        var regions=BuildRegions();
        work.Controls.Add(preview,0,0);
        work.Controls.Add(regions,1,0);
        work.SizeChanged+=(_,_)=>ArrangeWorkbench(work,preview,regions);
        shell.Controls.Add(work,0,2);

        var footer=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,Margin=new Padding(0,10,0,0),ColumnCount=1,RowCount=2};
        footer.Controls.Add(_message,0,0);
        _message.Margin=new Padding(0,0,0,7);
        footer.SizeChanged+=(_,_)=>_message.MaximumSize=new Size(Math.Max(1,footer.ClientSize.Width),0);
        var actions=Actions(_cancel,_apply,_save);
        actions.FlowDirection=FlowDirection.RightToLeft;
        footer.Controls.Add(actions,0,1);
        _apply.Visible=canApply;
        if(!canApply)
        {
            _message.AccessibleDescription=remotePreview?T("此接收端可以校验布局。","This receiver can validate the layout."):
                T("方案保存在本机，可在兼容接收端上使用。","The plan is saved locally and can be used with a compatible receiver.");
        }
        shell.Controls.Add(footer,0,3);
        Controls.Add(shell);
        ScreenBridgeTheme.Apply(this,canApply?_apply:_save);
        if(!SystemInformation.HighContrast)
        {
            _columnPixels.ForeColor=_rowPixels.ForeColor=ScreenBridgeTheme.Muted;
            _grid.BackgroundColor=ScreenBridgeTheme.DetailFill;
            _grid.DefaultCellStyle.SelectionBackColor=ScreenBridgeTheme.SelectedSurface;
            _grid.ColumnHeadersDefaultCellStyle.Padding=new Padding(4,5,4,5);
            _grid.CellPainting+=PaintRegionCheck;
        }
        _grid.ColumnHeadersDefaultCellStyle.WrapMode=DataGridViewTriState.True;
        _grid.DefaultCellStyle.Padding=new Padding(3,0,3,0);

        _parent.SelectedIndexChanged+=(_,_)=>LoadParent();
        _preset.SelectedIndexChanged+=(_,_)=>ApplyPreset();
        _fps.SelectedIndexChanged+=(_,_)=>{
            if(!_binding&&_current is { } plan&&_fps.SelectedIndex>=0)
                SetPlan(plan with {PlaybackFps=PlaybackRates[_fps.SelectedIndex]},writeWeights:false);
        };
        _columns.TextChanged+=(_,_)=>EditWeights(columns:true);
        _rows.TextChanged+=(_,_)=>EditWeights(columns:false);
        _columns.Leave+=(_,_)=>CommitWeights(columns:true);
        _rows.Leave+=(_,_)=>CommitWeights(columns:false);
        _grid.CurrentCellDirtyStateChanged+=(_,_)=>{if(_grid.IsCurrentCellDirty)_grid.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        _grid.CellValueChanged+=ChangeRegionCheck;
        _grid.SelectionChanged+=(_,_)=>SyncSelection();
        _merge.Click+=(_,_)=>ModifySlots(plan=>plan.Merge(SelectedIds()));
        _split.Click+=(_,_)=>ModifySlots(plan=>plan.Split(SelectedIds().Single()));
        _canvas.WeightsChanged+=OnDividersDragged;
        _canvas.RegionClicked+=SelectRegion;
        _save.Click+=async (_,_)=>await SaveAsync(false);
        _apply.Click+=async (_,_)=>await SaveAsync(true);
        Shown+=(_,_)=>Fit(Owner??this,true);
        DpiChanged+=(_,_)=>{WindowChrome.Apply(this);Fit(this,false);};
        ResizeEnd+=(_,_)=>Fit(this,false);
        _parent.SelectedIndex=0;
    }

    static string T(string chinese,string english)=>UiLanguage.Text(chinese,english);
    static Label Label(string name,string text="")=>new(){Name=name,Text=text,AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty};
    static RoundedButton Button(string name,string text)=>new(){Name=name,Text=text,AutoSize=true,MinimumSize=new Size(0,33),Margin=new Padding(0,0,6,0)};
    static FlowLayoutPanel Actions(params Control[] buttons)
    {
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Margin=Padding.Empty};
        actions.Controls.AddRange(buttons);
        return actions;
    }

    RoundedCard BuildSettings(string address)
    {
        var card=new RoundedCard{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1,RowCount=2,
            SurfaceColor=ScreenBridgeTheme.HeaderDeep,HighlightColor=ScreenBridgeTheme.HeaderGlow,
            OutlineColor=ScreenBridgeTheme.HeaderBorder,Padding=new Padding(12,10,12,10),Margin=new Padding(0,0,0,10)};
        var title=Label("SplitHeading",T($"接收端  {address}",$"Receiver  {address}"));
        title.Font=new Font(Font,FontStyle.Bold);
        title.Disposed+=(_,_)=>title.Font.Dispose();
        title.Margin=new Padding(3,0,0,8);
        card.Controls.Add(title,0,0);
        var fields=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,Margin=Padding.Empty,ColumnCount=_canApply?3:2,RowCount=1};
        for(var i=0;i<fields.ColumnCount;i++)fields.ColumnStyles.Add(new(SizeType.Percent,100f/fields.ColumnCount));
        fields.Controls.Add(Field(T("物理显示器","Physical display"),_parent),0,0);
        fields.Controls.Add(Field(T("布局预设","Layout preset"),_preset),1,0);
        if(_canApply)fields.Controls.Add(Field(T("串流帧率上限","Stream frame-rate limit"),_fps),2,0);
        card.Controls.Add(fields,0,1);
        return card;
    }

    static TableLayoutPanel Field(string title,Control editor,Label? detail=null)
    {
        var field=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1,RowCount=detail is null?2:3,Margin=new Padding(3,0,7,0)};
        var label=Label(editor.Name+"Label",title);
        label.Margin=new Padding(0,0,0,3);
        editor.Margin=Padding.Empty;
        editor.AccessibleName=title;
        field.Controls.Add(label,0,0);
        field.Controls.Add(editor,0,1);
        if(detail is not null)
        {
            detail.Margin=new Padding(0,3,0,0);
            field.Controls.Add(detail,0,2);
        }
        return field;
    }

    RoundedCard BuildPreview()
    {
        var card=WorkbenchCard();
        var label=Label("SplitCanvasHeading",T("分区预览","Layout preview"));
        card.Controls.Add(label,0,0);
        card.Controls.Add(_canvas,0,1);
        var hint=Label("SplitCanvasHint",T("拖动分割线调整比例，点击分区定位列表。","Drag a divider to resize. Click a region to select its row."));
        hint.Margin=new Padding(0,6,0,0);
        card.SizeChanged+=(_,_)=>hint.MaximumSize=new Size(Math.Max(1,card.ClientSize.Width-card.Padding.Horizontal),0);
        card.Controls.Add(hint,0,2);
        return card;
    }

    RoundedCard BuildRegions()
    {
        var card=WorkbenchCard();
        card.Controls.Add(Label("SplitRegionsHeading",T("分区列表","Regions")),0,0);
        _grid.AccessibleName=T("分区列表","Regions");
        _grid.Columns.Add(new DataGridViewCheckBoxColumn{Name="SplitSelected",HeaderText=T("连接","Use"),FillWeight=11});
        AddColumn(T("分区","Region"),12);
        AddColumn(T("实际像素","Pixels"),25);
        AddColumn(T("帧率","Rate"),13);
        AddColumn(T("建议缩放","Scale"),14);
        AddColumn(T("状态","Status"),25);
        card.Controls.Add(_grid,0,1);
        var actions=Actions(_merge,_split);
        actions.Margin=new Padding(0,7,0,0);
        card.Controls.Add(actions,0,2);
        return card;

        void AddColumn(string title,int weight)=>_grid.Columns.Add(new DataGridViewTextBoxColumn
            {HeaderText=title,ReadOnly=true,FillWeight=weight,SortMode=DataGridViewColumnSortMode.NotSortable});
    }

    static RoundedCard WorkbenchCard()
    {
        var card=new RoundedCard{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=new Padding(12),Margin=Padding.Empty};
        card.RowStyles.Add(new(SizeType.AutoSize));
        card.RowStyles.Add(new(SizeType.Percent,100));
        card.RowStyles.Add(new(SizeType.AutoSize));
        return card;
    }

    void ArrangeWorkbench(TableLayoutPanel work,RoundedCard preview,RoundedCard regions)
    {
        var compact=work.Width<LogicalToDeviceUnits(790);
        if(_compact==compact&&preview.Margin.Right+preview.Margin.Bottom>0)return;
        _compact=compact;
        var gap=LogicalToDeviceUnits(10);
        work.SuspendLayout();
        work.SetCellPosition(regions,compact?new(0,1):new(1,0));
        work.ColumnStyles[0].Width=compact?100:44;
        work.ColumnStyles[1].Width=compact?0:56;
        work.RowStyles[0].Height=compact?43:100;
        work.RowStyles[1].SizeType=compact?SizeType.Percent:SizeType.Absolute;
        work.RowStyles[1].Height=compact?57:0;
        preview.Margin=compact?new Padding(0,0,0,gap):new Padding(0,0,gap,0);
        work.ResumeLayout();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowChrome.Apply(this);
        _grid.RowTemplate.Height=LogicalToDeviceUnits(32);
        foreach(DataGridViewRow row in _grid.Rows)row.Height=_grid.RowTemplate.Height;
        WindowChrome.ApplyDarkScrollbars(_grid);
    }

    void Fit(Control anchor,bool initial)=>WindowChrome.ClampToWorkingArea(this,anchor,PreferredClient,MinimumWindow,resizeToPreferred:initial);
    DisplayInfo ParentDisplay=>_displays[_parent.SelectedIndex];
    int[] SelectedIds()=>_grid.SelectedRows.Cast<DataGridViewRow>().Select(row=>row.Tag).OfType<int>().ToArray();

    void LoadParent()
    {
        if(_parent.SelectedIndex<0)return;
        var display=ParentDisplay;
        var plan=_plans.GetValueOrDefault(display.Connector);
        if(plan is null||!plan.Matches(display))plan=DisplaySplitPlan.Create(display,1,1);
        try{plan.Calculate(display.Current);}catch(ArgumentException){plan=DisplaySplitPlan.Create(display,1,1);}
        SetPlan(plan,remember:false,resetSelection:true);
    }

    void ApplyPreset()
    {
        if(_binding||_current is not { } current)return;
        var index=_preset.SelectedIndex;
        if(index==CustomPreset)
        {
            if(_columns.Enabled||_rows.Enabled)(_columns.Enabled?_columns:_rows).Focus();
            else
            {
                _binding=true;
                try{_preset.SelectedIndex=0;}
                finally{_binding=false;}
                SetMessage(T("先选择左右、上下或九宫格布局，再调整比例。","Choose a side-by-side, stacked or grid layout before editing its ratio."));
            }
            return;
        }
        if(index<0||index>=SplitLayoutPresets.Sizes.Length)return;
        var (columns,rows)=SplitLayoutPresets.Sizes[index];
        var sameShape=current.ColumnWeights.Length==columns.Length&&current.RowWeights.Length==rows.Length;
        var keepSlots=sameShape&&current.Slots.All(slot=>slot.Columns==1&&slot.Rows==1);
        var plan=keepSlots?current:DisplaySplitPlan.Create(ParentDisplay,columns.Length,rows.Length) with {PlaybackFps=current.PlaybackFps};
        SetPlan(plan with {ColumnWeights=columns,RowWeights=rows},resetSelection:!keepSlots);
    }

    void EditWeights(bool columns)
    {
        if(_binding||_current is not { } plan)return;
        var editor=columns?_columns:_rows;
        var mode=ParentDisplay.Current;
        var parts=editor.Text.Replace('：',':').Split(':',StringSplitOptions.TrimEntries);
        var weights=Array.ConvertAll(parts,part=>int.TryParse(part,out var value)?value:0);
        var count=columns?plan.ColumnWeights.Length:plan.RowWeights.Length;
        var valid=weights.Length==count&&weights.All(weight=>weight is >=1 and <=32768);
        if(valid)
        {
            try{DisplaySplitPlan.Edges(columns?mode.Width:mode.Height,weights);}
            catch(ArgumentException){valid=false;}
        }
        SetAxisValidity(columns,valid);
        if(valid)
        {
            var normalized=SplitLayoutPresets.Normalize(weights);
            var next=columns?plan with {ColumnWeights=normalized}:plan with {RowWeights=normalized};
            SetPlan(next,writeWeights:false);
        }
        else UpdateActions();
    }

    void CommitWeights(bool columns)
    {
        if(_binding||_current is not { } plan||!(columns?_columnsValid:_rowsValid))return;
        _binding=true;
        try{WriteWeights(columns,plan);}
        finally{_binding=false;}
    }

    void OnDividersDragged(bool columns,int[] weights)
    {
        if(_current is not { } plan)return;
        SetAxisValidity(columns,true);
        SetPlan(columns?plan with {ColumnWeights=weights}:plan with {RowWeights=weights},writeWeights:false);
        CommitWeights(columns);
    }

    void SetAxisValidity(bool columns,bool valid)
    {
        if(columns)_columnsValid=valid;
        else _rowsValid=valid;
    }

    void WriteWeights(bool columns,DisplaySplitPlan plan)
    {
        var editor=columns?_columns:_rows;
        var value=string.Join(':',columns?plan.ColumnWeights:plan.RowWeights);
        if(editor.Text!=value)editor.Text=value;
    }

    void ModifySlots(Func<DisplaySplitPlan,DisplaySplitPlan> modify)
    {
        if(!ValidWeights||_current is not { } plan)return;
        try{SetPlan(modify(plan));}
        catch(ArgumentException)
        {
            SetMessage(T("请选择相邻且能组成矩形的区域。","Select adjacent regions that form a rectangle."),true);
        }
    }

    void ChangeRegionCheck(object? sender,DataGridViewCellEventArgs e)
    {
        if(_binding||e.RowIndex<0||e.ColumnIndex!=0||_current is not { } plan||_grid.Rows[e.RowIndex].Tag is not int id)return;
        var selected=_grid.Rows[e.RowIndex].Cells[0].Value is true;
        SetPlan(plan with {Slots=plan.Slots.Select(slot=>slot.Id==id?slot with {Selected=selected}:slot).ToArray()},writeWeights:false);
    }

    void PaintRegionCheck(object? sender,DataGridViewCellPaintingEventArgs e)
    {
        if(e.ColumnIndex!=0||e.RowIndex<0||e.Graphics is not { } graphics)return;
        e.Paint(e.ClipBounds,DataGridViewPaintParts.Background|DataGridViewPaintParts.Border|
            DataGridViewPaintParts.SelectionBackground|DataGridViewPaintParts.Focus);
        var check=e.FormattedValue is true;
        var side=LogicalToDeviceUnits(14);
        var bounds=new Rectangle(e.CellBounds.X+(e.CellBounds.Width-side)/2,e.CellBounds.Y+(e.CellBounds.Height-side)/2,side,side);
        using var fill=new SolidBrush(check?ScreenBridgeTheme.Accent:ScreenBridgeTheme.InputSurface);
        RoundedGeometry.Paint(graphics,bounds,LogicalToDeviceUnits(3),fill,
            check?ScreenBridgeTheme.Accent:ScreenBridgeTheme.Muted,WindowChrome.DpiStroke(DeviceDpi));
        if(check)
        {
            using var mark=new Pen(ScreenBridgeTheme.PrimaryInk,WindowChrome.DpiStroke(DeviceDpi)+0.5f);
            graphics.DrawLines(mark,[new PointF(bounds.Left+side*.23f,bounds.Top+side*.52f),
                new PointF(bounds.Left+side*.43f,bounds.Top+side*.70f),new PointF(bounds.Left+side*.78f,bounds.Top+side*.33f)]);
        }
        e.Handled=true;
    }

    void SelectRegion(int id,bool additive)
    {
        var row=_grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row=>Equals(row.Tag,id));
        if(row is null)return;
        var selected=row.Selected;
        _binding=true;
        try
        {
            if(!additive)
            {
                _grid.CurrentCell=row.Cells[1];
                _grid.ClearSelection();
            }
            row.Selected=!additive||!selected;
            if(_grid.Visible&&row.Visible&&!row.Displayed)_grid.FirstDisplayedScrollingRowIndex=row.Index;
        }
        finally{_binding=false;}
        SyncSelection();
    }

    void SetPlan(DisplaySplitPlan plan,bool remember=true,bool writeWeights=true,bool resetSelection=false)
    {
        var display=ParentDisplay;
        var regions=plan.Calculate(display.Current);
        _current=plan;
        if(remember)_plans[display.Connector]=plan;
        _binding=true;
        try
        {
            if(writeWeights)
            {
                _columnsValid=_rowsValid=true;
                WriteWeights(true,plan);
                WriteWeights(false,plan);
            }
            _preset.SelectedIndex=SplitLayoutPresets.Identify(plan);
            _fps.SelectedIndex=Array.IndexOf(PlaybackRates,plan.PlaybackFps);
            UpdateRows(display,regions,plan.RegionRate(display.Current.Rate),resetSelection);
            _canvas.SetLayout(display.Current,plan,regions.Select(region=>region with {ModeSupported=RegionSupported(region)}).ToArray());
            _columnPixels.Text=AxisPixels(display.Current.Width,plan.ColumnWeights);
            _rowPixels.Text=AxisPixels(display.Current.Height,plan.RowWeights);
        }
        finally{_binding=false;}
        UpdateActions(regions);
    }

    static string AxisPixels(int length,int[] weights)
    {
        var edges=DisplaySplitPlan.Edges(length,weights);
        return string.Join(" / ",edges.Zip(edges.Skip(1),(from,to)=>to-from))+" px";
    }

    void UpdateRows(DisplayInfo display,SplitRegion[] regions,double rate,bool resetSelection)
    {
        var sameRows=!resetSelection&&_grid.Rows.Count==regions.Length&&
            _grid.Rows.Cast<DataGridViewRow>().Zip(regions,(row,region)=>Equals(row.Tag,region.Id)).All(match=>match);
        var selected=resetSelection?[]:SelectedIds().ToHashSet();
        if(!sameRows)_grid.Rows.Clear();
        for(var i=0;i<regions.Length;i++)
        {
            var region=regions[i];
            var dpi=RecommendedScale(display,region);
            var ok=RegionSupported(region);
            object[] values=[region.Selected,$"{region.Id}",$"{region.Width} × {region.Height}",$"{rate:0.##}",dpi is { } value?$"{value}%":"—",
                ok?T("可用","Supported"):T("尺寸不支持","Unsupported size")];
            var row=sameRows?_grid.Rows[i]:_grid.Rows[_grid.Rows.Add()];
            row.Tag=region.Id;
            row.SetValues(values);
            if(!SystemInformation.HighContrast)row.Cells[5].Style.ForeColor=ok?ScreenBridgeTheme.Accent:ScreenBridgeTheme.Warning;
        }
        if(!sameRows)
        {
            _grid.ClearSelection();
            foreach(DataGridViewRow row in _grid.Rows)if(row.Tag is int id)row.Selected=selected.Contains(id);
        }
    }

    bool RegionSupported(SplitRegion region)=>region.ModeSupported&&(!_canApply||region.Width<=_splitWidth&&region.Height<=_splitHeight);

    static int? RecommendedScale(DisplayInfo parent,SplitRegion region)
    {
        if(parent.WidthMm<=0||parent.HeightMm<=0)return null;
        var part=parent with {Parent=parent.Connector,WidthMm=(int)Math.Round((double)parent.WidthMm*region.Width/parent.Current.Width),
            HeightMm=(int)Math.Round((double)parent.HeightMm*region.Height/parent.Current.Height)};
        return Profiles.RecommendDpi(part,new Profile(region.Width,region.Height,(int)Math.Round(parent.Current.Rate),8000));
    }

    void SetMessage(string message,bool warning=false)
    {
        _message.Text=message;
        if(!SystemInformation.HighContrast)_message.ForeColor=warning?ScreenBridgeTheme.Warning:ScreenBridgeTheme.Muted;
    }

    void UpdateActions(SplitRegion[]? regions=null)
    {
        if(_current is not { } plan)return;
        _parent.Enabled=!_saving&&_displays.Length>1;
        _preset.Enabled=_grid.Enabled=_canvas.Enabled=!_saving;
        _columns.Enabled=!_saving&&plan.ColumnWeights.Length>1;
        _rows.Enabled=!_saving&&plan.RowWeights.Length>1;
        _fps.Enabled=!_saving&&(_columns.Enabled||_rows.Enabled);
        if(!SystemInformation.HighContrast)
        {
            _columnPixels.ForeColor=_columnsValid?ScreenBridgeTheme.Muted:ScreenBridgeTheme.Warning;
            _rowPixels.ForeColor=_rowsValid?ScreenBridgeTheme.Muted:ScreenBridgeTheme.Warning;
        }
        regions??=plan.Calculate(ParentDisplay.Current);
        var count=regions.Count(region=>region.Selected);
        var minimum=DisplaySplitPlan.MinimumBitrate(regions);
        var overBudget=_budgetKbps>0&&minimum>_budgetKbps;
        var invalid=regions.Count(region=>region.Selected&&!RegionSupported(region));
        var full=plan.ColumnWeights.Length==1&&plan.RowWeights.Length==1;
        _save.Enabled=!_saving&&ValidWeights;
        _apply.Enabled=_canApply&&!_saving&&ValidWeights&&(full||count is >=1 and <=2&&invalid==0&&!overBudget);
        SyncSelection();
        if(_saving){SetMessage(T("正在校验布局…","Checking layout…"));return;}
        if(!ValidWeights)
        {
            var axis=!_columnsValid?_columns:_rows;
            var segments=!_columnsValid?plan.ColumnWeights.Length:plan.RowWeights.Length;
            SetMessage(T($"{axis.AccessibleName}需要 {segments} 个正整数，用冒号分隔。预览保留上一次有效尺寸。",
                $"{axis.AccessibleName} needs {segments} positive integers separated by colons. Showing the last valid size."),true);
            return;
        }
        if(full)
        {
            SetMessage(_canApply?T("使用整屏布局时，连接将恢复为一块独立显示器。","Full display uses one extended display."):
                T("可保存布局方案。","You can save the layout plan."));
            return;
        }
        var summary=T($"已勾选 {count} 区 · 最低码率 {minimum/1000d:0.#} Mbps",$"{count} selected · At least {minimum/1000d:0.#} Mbps");
        if(_budgetKbps>0)summary+=T($" / {_budgetKbps/1000d:0.#} Mbps 设备预算",$" / {_budgetKbps/1000d:0.#} Mbps available");
        if(invalid>0)summary+=T($" · {invalid} 区尺寸不支持",$" · {invalid} unsupported");
        if(_canApply&&count>2)summary+=T(" · 设备最多同时连接两区"," · Up to two active regions");
        SetMessage(summary,invalid>0||overBudget||_canApply&&count is 0 or >2);
    }

    void SyncSelection()
    {
        if(_binding)return;
        var ids=SelectedIds();
        _canvas.FocusRegions(ids);
        _merge.Enabled=!_saving&&ValidWeights&&ids.Length>=2;
        _split.Enabled=!_saving&&ValidWeights&&ids.Length==1&&_current?.Slots.Any(slot=>slot.Id==ids[0]&&(slot.Columns>1||slot.Rows>1))==true;
    }

    async Task SaveAsync(bool apply)
    {
        if(_saving||!ValidWeights||_current is not { } plan||apply&&!_apply.Enabled)return;
        _saving=true;
        UpdateActions();
        string? errorMessage=null;
        try
        {
            _plans[plan.Connector]=plan;
            foreach(var item in _plans.Values.Where(plan=>_displays.Any(plan.Matches)))
            {
                var display=_displays.Single(item.Matches);
                var local=item.Calculate(display.Current);
                var remote=await _verify(item);
                if(remote is null)continue;
                if(remote.ParentWidth!=display.Current.Width||remote.ParentHeight!=display.Current.Height||
                    Math.Abs(remote.RefreshRate-display.Current.Rate)>.01||
                    !remote.Regions.Select(region=>region with {ModeSupported=true}).SequenceEqual(local.Select(region=>region with {ModeSupported=true})))
                    throw new InvalidOperationException(T("接收端显示模式已变化，请刷新后重试。","Receiver display changed. Refresh and retry."));
                if(apply&&item==plan&&(item.ColumnWeights.Length>1||item.RowWeights.Length>1)&&
                    (!remote.BudgetFits||remote.Regions.Any(region=>region.Selected&&!region.ModeSupported)))
                    throw new InvalidOperationException(T("所选分区超出接收端的解码预算或支持的模式。可降低帧率或调整分区。",
                        "The selected regions exceed the receiver's decoding budget or supported modes. Lower the frame rate or adjust the regions."));
            }
            AppliedPlan=apply?plan:null;
            DialogResult=DialogResult.OK;
        }
        catch(Exception error) when(error is IOException or InvalidOperationException or HttpRequestException or OperationCanceledException or ArgumentException)
        {
            errorMessage=error.Message;
        }
        finally
        {
            _saving=false;
            if(!IsDisposed)
            {
                UpdateActions();
                if(errorMessage is not null)SetMessage(errorMessage,true);
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if(_saving&&DialogResult!=DialogResult.OK&&e.CloseReason==CloseReason.UserClosing)
        {
            DialogResult=DialogResult.None;
            e.Cancel=true;
        }
    }
}
