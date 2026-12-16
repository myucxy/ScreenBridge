using System.Net;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    readonly FlowLayoutPanel _receiverNavigation = new() { Dock=DockStyle.Fill, FlowDirection=FlowDirection.TopDown, WrapContents=false, AutoScroll=true, Margin=Padding.Empty };
    readonly Label _receiverTitle = new() { AutoSize=true };
    readonly RoundedLabel _receiverStatus = new() { AutoSize=true, Padding=new Padding(9,4,9,4), Margin=new Padding(0,0,11,0) };
    readonly Label _receiverSummary = new() { AutoSize=true };
    readonly Label _planState = new() { AutoSize=true };
    readonly Label _planSummary = new() { AutoSize=true };
    readonly RoundedLabel _planScreens = new() { AutoSize=true, Padding=new Padding(8,4,8,4), Margin=new Padding(0,3,0,10), FillColor=ScreenBridgeTheme.TagFill };
    readonly Label _planHint = new() { AutoSize=true };
    readonly Label _emptyDisplays = new() { AutoSize=true };
    readonly RoundedLabel _displayDetails = new() { Name="DisplayDetails", AutoSize=true, Dock=DockStyle.Top, Padding=new Padding(13,10,13,10), Margin=new Padding(3,7,3,0), Visible=false, CornerRadius=8, FillColor=ScreenBridgeTheme.DetailFill, OutlineColor=ScreenBridgeTheme.DetailBorder };
    OutputSelection? _expandedDisplay;
    DisplayInfo? _lastExpandedDisplay;
    readonly RoundedButton _primaryAction = new() { Name="ConnectDisplays" };
    readonly RoundedButton _savePlan = new() { Name="SaveDisplayPlan" };
    readonly RoundedButton _disconnectAction = new() { Name="DisconnectDisplays" };
    readonly RoundedButton _refreshAction = new();
    readonly RoundedButton _splitDisplayAction = new() { Name="SplitDisplay", AutoSize=true, Visible=false };
    readonly RoundedButton _removeReceiverAction = new() { Name="RemoveReceiver" };
    readonly RoundedButton _firstReceiverAction = new() { Name="AddFirstReceiver", AutoSize=true };
    readonly ToolTip _dashboardTips=new();
    readonly Dictionary<string,RoundedButton> _receiverButtons = new(StringComparer.Ordinal);
    readonly Dictionary<string,OutputSelection[]> _drafts = new(StringComparer.Ordinal);
    readonly Dictionary<string,BoxStatus> _inventories = new(StringComparer.Ordinal);
    readonly Dictionary<string,BoxInfo> _receiverInfo = new(StringComparer.Ordinal);
    readonly Dictionary<string,string> _receiverDeviceIds = new(StringComparer.Ordinal);
    readonly Dictionary<string,string> _repairReasons = new(StringComparer.Ordinal);
    readonly HashSet<string> _offlineReceivers = new(StringComparer.Ordinal);
    CancellationTokenSource? _connectCancellation;
    bool _userBusy;
    bool _primaryDisconnect;
    bool _sizingReceiverButtons;
    TableLayoutPanel _advanced = null!;
    RoundedCard? _settingsPowerCard;
    Form _settingsWindow = null!;
    Label _settingsStatus = null!;
    RoundedLabel _settingsReceiver = null!;
    readonly List<Control> _receiverSettings=[];
    Control _receiverEmptyState = null!;
    Control _displayWorkspace = null!;

    void BuildDashboard()
    {
        SuspendLayout();
        ClientSize=new Size(1120,640);
        MinimumSize=new Size(760,500);
        StartPosition=FormStartPosition.CenterScreen;
        _baseFont=new Font("Segoe UI",10);
        _titleFont=new Font("Segoe UI",23,FontStyle.Bold);
        Font=_baseFont;

        var frame=new TableLayoutPanel { Dock=DockStyle.Fill, RowCount=1, ColumnCount=2, Margin=Padding.Empty };
        frame.ColumnStyles.Add(new(SizeType.Absolute,200));
        frame.ColumnStyles.Add(new(SizeType.Percent,100));
        frame.RowStyles.Add(new(SizeType.Percent,100));
        frame.GrowStyle=TableLayoutPanelGrowStyle.FixedSize;
        Controls.Add(frame);

        var side=new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(14,18,14,14), RowCount=6, ColumnCount=1, Margin=Padding.Empty };
        side.RowStyles.Add(new(SizeType.Absolute,60));
        side.RowStyles.Add(new(SizeType.Absolute,42));
        side.RowStyles.Add(new(SizeType.Absolute,42));
        side.RowStyles.Add(new(SizeType.Absolute,38));
        side.RowStyles.Add(new(SizeType.Percent,100));
        side.RowStyles.Add(new(SizeType.Absolute,46));
        side.ColumnStyles.Add(new(SizeType.Percent,100));
        frame.Controls.Add(side,0,0);
        var brand=Stack(FlowDirection.LeftToRight);
        _brandImage=BrandIcon.ToBitmap();
        brand.Controls.Add(new PictureBox { Size=new Size(39,39), SizeMode=PictureBoxSizeMode.Zoom, Image=_brandImage, Margin=new Padding(0,1,9,0) });
        var brandText=Stack();
        var name=SectionTitle("屏桥","ScreenBridge");
        brandText.Controls.Add(name);
        var subtitle=new Label { AutoSize=true, Margin=new Padding(0,2,0,0) };
        Bind(subtitle,"ScreenBridge","LAN displays");
        brandText.Controls.Add(subtitle);
        brand.Controls.Add(brandText);
        side.Controls.Add(brand,0,0);

        var allDisplays=new RoundedButton { Name="OpenAllDisplays", Dock=DockStyle.Fill, Margin=new Padding(0,0,0,6), TextAlign=ContentAlignment.MiddleLeft };
        _openAllDisplaysButton=allDisplays;
        Bind(allDisplays,"全部显示器","All displays");
        allDisplays.Click+=(_,_)=>{
            _receiverFilter=null;
            SwitchView(DashboardView.Receiver);
            UpdateOutputList();
        };
        _actionButtons.Add(allDisplays);
        side.Controls.Add(allDisplays,0,1);

        var displayLayout=new RoundedButton { Name="OpenDisplayLayout", Dock=DockStyle.Fill, Margin=new Padding(0,0,0,6), TextAlign=ContentAlignment.MiddleLeft };
        _openDisplayLayoutButton=displayLayout;
        Bind(displayLayout,"显示布局","Display layout");
        displayLayout.Click+=(_,_)=>SwitchView(DashboardView.DisplayLayout);
        _actionButtons.Add(displayLayout);
        side.Controls.Add(displayLayout,0,2);

        var receiverNavHeader=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=1, Margin=new Padding(0,6,0,5) };
        receiverNavHeader.ColumnStyles.Add(new(SizeType.Percent,100));
        receiverNavHeader.ColumnStyles.Add(new(SizeType.Absolute,34));
        receiverNavHeader.RowStyles.Add(new(SizeType.Percent,100));
        var receiverNavTitle=SectionTitle("已添加接收端","Receivers");
        receiverNavTitle.Anchor=AnchorStyles.Left;
        receiverNavTitle.Margin=new Padding(0);
        receiverNavHeader.Controls.Add(receiverNavTitle,0,0);
        var add=(RoundedButton)ActionButton("+","+",ShowAddReceiver);
        add.Name="AddReceiver";
        add.AutoSize=false;
        add.Dock=DockStyle.Fill;
        add.Margin=Padding.Empty;
        receiverNavHeader.Controls.Add(add,1,0);
        side.Controls.Add(receiverNavHeader,0,3);
        side.Controls.Add(_receiverNavigation,0,4);
        _receiverNavigation.HorizontalScroll.Maximum=0;
        _receiverNavigation.HorizontalScroll.Enabled=false;
        _receiverNavigation.HorizontalScroll.Visible=false;
        _receiverNavigation.HandleCreated+=(_,_)=>WindowChrome.ApplyDarkScrollbars(_receiverNavigation);
        _receiverNavigation.SizeChanged+=(_,_)=>SizeReceiverButtons();
        _receiverNavigation.Layout+=(_,_)=>SizeReceiverButtons();

        var settings=new RoundedButton { Name="OpenSettings", Dock=DockStyle.Fill, Margin=new Padding(0,6,0,0), TextAlign=ContentAlignment.MiddleLeft };
        _openSettingsButton=settings;
        Bind(settings,"设置","Settings");
        settings.Click+=(_,_)=>OpenSettings();
        _actionButtons.Add(settings);
        side.Controls.Add(settings,0,5);
        _translate.Add(()=>{
            var label=UiLanguage.Text("添加接收端","Add receiver");
            add.AccessibleName=label;
            _dashboardTips.SetToolTip(add,label);
        });

        var workspaceHost=new Panel { Dock=DockStyle.Fill, Margin=Padding.Empty };
        frame.Controls.Add(workspaceHost,1,0);
        var scroll=new Panel { Dock=DockStyle.Fill, AutoScroll=true, Margin=Padding.Empty };
        _receiverScroll=scroll;
        scroll.HandleCreated+=(_,_)=>WindowChrome.ApplyDarkScrollbars(scroll);
        workspaceHost.Controls.Add(scroll);
        BuildDisplayLayoutPage();
        workspaceHost.Controls.Add(_displayLayoutPage);
        var content=new TableLayoutPanel { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(22,21,22,16), Margin=Padding.Empty };
        content.ColumnStyles.Add(new(SizeType.Percent,100));
        scroll.Controls.Add(content);
        var header=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=2, Padding=new Padding(23,17,18,15), Margin=new Padding(0,0,0,16), MinimumSize=new Size(0,112), CornerRadius=15,
            SurfaceColor=ScreenBridgeTheme.HeaderDeep, HighlightColor=ScreenBridgeTheme.HeaderGlow, OutlineColor=ScreenBridgeTheme.HeaderBorder };
        header.ColumnStyles.Add(new(SizeType.Percent,100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        header.Controls.Add(_receiverTitle,0,0);
        _receiverTitle.Font=_titleFont;
        _receiverSummary.Margin=new Padding(0,3,0,0);
        header.Controls.Add(_receiverStatus,0,1);
        header.Controls.Add(_receiverSummary,0,2);
        var headerActions=Stack(FlowDirection.LeftToRight);
        headerActions.Anchor=AnchorStyles.Right;
        Bind(_showAllDisplaysButton,"查看全部","Show all");
        _showAllDisplaysButton.Margin=new Padding(0,0,8,0);
        _showAllDisplaysButton.Click+=(_,_)=>{
            _receiverFilter=null;
            UpdateOutputList();
        };
        _actionButtons.Add(_showAllDisplaysButton);
        WireAction(_refreshAction,"刷新全部","Refresh all",()=>_receiverFilter is { } addr ? RefreshSingleReceiverAsync(addr,CancellationToken.None) : RefreshAllReceiversAsync(CancellationToken.None));
        _refreshAction.AutoSize=true;
        _refreshAction.Margin=new Padding(0,0,8,0);
        WireAction(_splitDisplayAction,"显示拆分","Display split",()=>_receiverFilter is { } addr?ShowSplitLayout(addr):Task.CompletedTask);
        _splitDisplayAction.Margin=new Padding(0,0,8,0);
        WireAction(_headerAddReceiverButton,"+ 添加设备","+ Add receiver",ShowAddReceiver);
        _headerAddReceiverButton.Margin=Padding.Empty;
        Bind(_removeReceiverAction,"移除","Remove");
        _removeReceiverAction.AutoSize=true;
        _removeReceiverAction.Margin=Padding.Empty;
        _removeReceiverAction.Click+=async (_,_)=>{
            var target=_receiverFilter??_client?.Address.ToString();
            if(target is not null) await PromptRemoveReceiver(target);
        };
        _actionButtons.Add(_removeReceiverAction);
        headerActions.Controls.AddRange([_showAllDisplaysButton,_refreshAction,_splitDisplayAction,_headerAddReceiverButton,_removeReceiverAction]);
        header.Controls.Add(headerActions,1,0);
        header.SetRowSpan(headerActions,3);
        void UpdateHeaderSummaryWidth()=>_receiverSummary.MaximumSize=new Size(Math.Max(1,header.ClientSize.Width-header.Padding.Horizontal-headerActions.Width-headerActions.Margin.Horizontal-header.LogicalToDeviceUnits(12)),0);
        header.SizeChanged+=(_,_)=>UpdateHeaderSummaryWidth();
        headerActions.SizeChanged+=(_,_)=>UpdateHeaderSummaryWidth();
        _translate.Add(()=>{
            var tip=UiLanguage.Text("删除当前接收端并清理本机配置与空闲虚拟屏","Remove this receiver and clean up saved settings and unused virtual displays");
            _removeReceiverAction.AccessibleName=UiLanguage.Text("删除接收端","Remove receiver");
            _dashboardTips.SetToolTip(_removeReceiverAction,tip);
            UpdateHeaderSummaryWidth();
        });
        content.Controls.Add(header);
        var emptyState=new RoundedCard { Name="ReceiverEmptyState", Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(22,24,22,24), Margin=Padding.Empty };
        var emptyTitle=SectionTitle("连接第一台接收端","Connect your first receiver");
        emptyTitle.Anchor=AnchorStyles.None;
        var emptyHint=new Label { AutoSize=true, Anchor=AnchorStyles.None, Margin=new Padding(0,4,0,12), TextAlign=ContentAlignment.MiddleCenter };
        Bind(emptyHint,"输入接收端等待页上显示的 IP 地址。","Enter the IP address shown on the receiver’s standby screen.");
        emptyState.Controls.Add(emptyTitle,0,0);
        emptyState.Controls.Add(emptyHint,0,1);
        WireAction(_firstReceiverAction,"添加接收端","Add receiver",ShowAddReceiver);
        _firstReceiverAction.Anchor=AnchorStyles.None;
        emptyState.Controls.Add(_firstReceiverAction,0,2);
        content.Controls.Add(emptyState);

        var columns=new TableLayoutPanel { Dock=DockStyle.Top, AutoSize=true, ColumnCount=2, Margin=Padding.Empty };
        columns.ColumnStyles.Add(new(SizeType.Percent,100));
        columns.ColumnStyles.Add(new(SizeType.Absolute,278));
        content.Controls.Add(columns);
        _translate.Add(()=>emptyHint.MaximumSize=new Size(Math.Max(ScaleWidth(180),emptyState.ClientSize.Width-emptyState.Padding.Horizontal),0));
        emptyState.SizeChanged+=(_,_)=>emptyHint.MaximumSize=new Size(Math.Max(ScaleWidth(180),emptyState.ClientSize.Width-emptyState.Padding.Horizontal),0);
        _displayWorkspace=columns;
        _receiverEmptyState=emptyState;
        var displays=new RoundedCard { AutoSize=true, Dock=DockStyle.Top, ColumnCount=1, Padding=new Padding(14,13,14,13), Margin=new Padding(0,0,15,0) };
        displays.ColumnStyles.Add(new(SizeType.Percent,100));
        columns.Controls.Add(displays,0,0);
        var displaysHeader=new TableLayoutPanel { AutoSize=true, Dock=DockStyle.Top, ColumnCount=2, Margin=new Padding(0,0,0,6) };
        displaysHeader.ColumnStyles.Add(new(SizeType.Percent,100));
        displaysHeader.ColumnStyles.Add(new(SizeType.AutoSize));
        var displaysTitle=SectionTitle("跨接收端显示器列表","All receiver displays");
        displaysTitle.Anchor=AnchorStyles.Left;
        displaysTitle.Margin=new Padding(0,4,8,0);
        displaysHeader.Controls.Add(displaysTitle,0,0);
        var batchActions=Stack(FlowDirection.LeftToRight);
        batchActions.Anchor=AnchorStyles.Right;
        displaysHeader.Controls.Add(batchActions,1,0);
        displays.Controls.Add(displaysHeader);
        BuildUnifiedFilterBar(displays,batchActions);
        displays.Controls.Add(_emptyDisplays);
        displays.Controls.Add(_outputList);
        _outputList.Dock=DockStyle.Top;
        _outputList.ReadOnly=false;
        _outputList.MultiSelect=false;
        _outputList.EnableHeadersVisualStyles=false;
        _outputList.BorderStyle=BorderStyle.None;
        _outputList.Height=166;
        _outputList.RowTemplate.Height=53;
        _outputList.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        _outputList.ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.Single;
        _outputList.ColumnHeadersHeightChanged+=(_,_)=>_outputList.FitRows();
        _outputList.Columns.Add(new DataGridViewCheckBoxColumn { AutoSizeMode=DataGridViewAutoSizeColumnMode.None, Width=34, MinimumWidth=30 });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=23, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=17, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=21, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=21, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewButtonColumn { FillWeight=18, MinimumWidth=90, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true, FlatStyle=FlatStyle.Flat, UseColumnTextForButtonValue=false });
        _translate.Add(()=>{
            string[] titles=["",UiLanguage.Text("接收端","Receiver"),UiLanguage.Text("显示器","Display"),UiLanguage.Text("实际输出","Current output"),UiLanguage.Text("状态","Status"),""];
            for(var i=0;i<titles.Length;i++)_outputList.Columns[i].HeaderText=titles[i];
        });
        _outputList.CurrentCellDirtyStateChanged+=(_,_)=>{ if(_outputList.IsCurrentCellDirty)_outputList.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _outputList.CellValueChanged+=(_,args)=>{
            if(_renderingOutputs||args.RowIndex<0||args.ColumnIndex!=0)return;
            OnUnifiedGridCheckboxChanged(args.RowIndex);
        };
        _outputList.CellContentClick+=async (_,args)=>{
            if(args.RowIndex>=0&&args.ColumnIndex==5)
                await HandleUnifiedRowAction(_outputList.Rows[args.RowIndex].Tag);
        };
        _outputList.DetailsRequested+=async tag=>await HandleUnifiedRowAction(tag);
        displays.Controls.Add(_displayDetails);
        Bind(_unifiedTableHint,"提示：点击左侧任意接收端可快速筛选该设备；勾选离线设备会保留在默认方案中，连接时自动跳过。","Tip: Click any receiver in the sidebar to filter it. Checked offline displays stay in your plan and are skipped on connect.");
        displays.Controls.Add(_unifiedTableHint);
        displays.SizeChanged+=(_,_)=>{
            var w=Math.Max(1,displays.ClientSize.Width-displays.Padding.Horizontal);
            _displayDetails.MaximumSize=new Size(Math.Max(1,w-_displayDetails.Margin.Horizontal),0);
            _unifiedTableHint.MaximumSize=new Size(w,0);
        };
        displays.Controls.Add(_legacyProfileLabel=new Label { AutoSize=true });
        Bind(_legacyProfileLabel,"串流档位","Streaming profile");
        _profiles.Dock=DockStyle.Top;
        displays.Controls.Add(_profiles);
        _profiles.SelectedIndexChanged+=(_,_)=>UpdateDpi();

        var plan=new RoundedCard { AutoSize=true, Dock=DockStyle.Top, ColumnCount=1, Padding=new Padding(16), Margin=Padding.Empty, HighlightColor=ScreenBridgeTheme.PanelRaised };
        plan.ColumnStyles.Add(new(SizeType.Percent,100));
        columns.Controls.Add(plan,1,0);
        var planHeader=new TableLayoutPanel { AutoSize=true, Dock=DockStyle.Top, ColumnCount=2, Margin=Padding.Empty };
        planHeader.ColumnStyles.Add(new(SizeType.Percent,100));
        planHeader.ColumnStyles.Add(new(SizeType.AutoSize));
        planHeader.Controls.Add(SectionTitle("统一连接方案","Connection plan"),0,0);
        _planState.Anchor=AnchorStyles.Right;
        _planState.Margin=new Padding(0,0,0,6);
        planHeader.Controls.Add(_planState,1,0);
        plan.Controls.Add(planHeader,0,0);
        _planSummary.Margin=new Padding(0,6,0,2);
        var planLabels=new[]{_planSummary,_planScreens,_planHint};
        for(var index=0;index<planLabels.Length;index++)
        {
            var label=planLabels[index];
            plan.Controls.Add(label,0,index+1);
        }
        Bind(_signIn,"登录 Windows 后自动连接已选","Connect selected at sign-in");
        Bind(_followPower,"跟随 Windows 熄屏和唤醒","Follow Windows display power");
        _signIn.CheckedChanged+=(_,_)=>{if(!_renderingOutputs)ApplyUnifiedPreferenceToggle(p=>p with {ResumeAtSignIn=_signIn.Checked},updateStartup:true);};
        _followPower.CheckedChanged+=(_,_)=>{if(!_renderingOutputs)ApplyUnifiedPreferenceToggle(p=>p with {FollowWindows=_followPower.Checked},updateStartup:false);};
        _planLayoutDivider=new Panel { Dock=DockStyle.Top, Height=1, Margin=new Padding(0,10,0,4) };
        Bind(_jumpToLayoutButton,"排列已连屏幕布局  →","Arrange display layout  →");
        _jumpToLayoutButton.Click+=(_,_)=>SwitchView(DashboardView.DisplayLayout);
        _actionButtons.Add(_jumpToLayoutButton);
        var planActions=new Control[]{_signIn,_followPower,_primaryAction,_savePlan,_disconnectAction,_planLayoutDivider,_jumpToLayoutButton};
        for(var index=0;index<planActions.Length;index++)
        {
            var control=planActions[index];
            control.Dock=DockStyle.Top;
            if(control!=_planLayoutDivider)
            {
                control.Margin=new Padding(0,6,0,0);
                control.MinimumSize=new Size(0,control is Button?38:37);
            }
            plan.Controls.Add(control,0,index+4);
        }
        plan.SizeChanged+=(_,_)=>{
            var width=Math.Max(1,plan.ClientSize.Width-plan.Padding.Horizontal);
            foreach(var label in planLabels)label.MaximumSize=new Size(width,0);
        };
        _primaryAction.Click+=async (_,_)=>{
            if(_connectCancellation is { } run){run.Cancel();UpdateDashboard();return;}
            await Act(DashboardConnect,userAction:true);
        };
        WireAction(_savePlan,"仅保存为默认方案","Save as default",()=>{SaveAllDrafts();return Task.CompletedTask;});
        WireAction(_disconnectAction,"全部断开","Disconnect all",DisconnectAllAsync);

        _status.AutoSize=true;
        content.Controls.Add(_actionStatus);
        content.Controls.Add(_status);
        content.SizeChanged+=(_,_)=>{
            var maxW=Math.Max(1,content.ClientSize.Width-content.Padding.Horizontal);
            _actionStatus.MaximumSize=new Size(maxW,0);
            _status.MaximumSize=new Size(maxW,0);
        };
        BuildSettings();
        void ApplyDashboardDpiMetrics()
        {
            frame.ColumnStyles[0].Width=ScaleWidth(200);
            side.RowStyles[0].Height=ScaleWidth(60);
            side.RowStyles[1].Height=ScaleWidth(42);
            side.RowStyles[2].Height=ScaleWidth(42);
            side.RowStyles[3].Height=ScaleWidth(38);
            side.RowStyles[5].Height=ScaleWidth(46);
            if(columns.ColumnStyles.Count>1)columns.ColumnStyles[1].Width=ScaleWidth(278);
            var chipMinH=ScaleWidth(28);
            var chipPad=new Padding(ScaleWidth(9),ScaleWidth(3),ScaleWidth(9),ScaleWidth(3));
            foreach(var chip in new Control[]{_filterAllChip,_filterConnectedChip,_filterAvailableChip,_filterAttentionChip,_selectAvailableButton,_clearSelectionButton})
            {
                chip.Padding=chipPad;
                chip.MinimumSize=new Size(0,chipMinH);
            }
            foreach(var control in planActions)
                if(control!=_planLayoutDivider)
                    control.MinimumSize=new Size(0,ScaleWidth(control is Button?38:34));
        }
        void ResponsiveLayout()
        {
            var narrow=scroll.ClientSize.Width<ScaleWidth(820);
            if(columns.Tag is bool previous&&previous==narrow)return;
            columns.Tag=narrow;
            columns.SuspendLayout();
            columns.Controls.Remove(plan);
            columns.ColumnCount=narrow?1:2;
            columns.RowCount=narrow?2:1;
            columns.Controls.Add(plan,narrow?0:1,narrow?1:0);
            displays.Margin=narrow?new Padding(0,0,0,ScaleWidth(13)):new Padding(0,0,ScaleWidth(15),0);
            columns.ResumeLayout();
        }
        scroll.SizeChanged+=(_,_)=>ResponsiveLayout();
        DpiChanged+=(_,_)=>{
            WindowChrome.Apply(this);
            WindowChrome.ApplyDarkScrollbars(scroll);
            WindowChrome.ApplyDarkScrollbars(_receiverNavigation);
            ApplyDashboardDpiMetrics();
            SizeReceiverButtons();
            ResponsiveLayout();
            WindowChrome.ClampToWorkingArea(this,this,new Size(1120,640),new Size(760,500),clampLocation:false);
        };
        ResizeEnd+=(_,_)=>WindowChrome.ClampToWorkingArea(this,this,new Size(1120,640),new Size(760,500));
        Shown+=(_,_)=>{
            WindowChrome.ClampToWorkingArea(this,this,new Size(1120,640),new Size(760,500));
            ApplyDashboardDpiMetrics();
            ResponsiveLayout();
            SizeReceiverButtons();
        };
        ScreenBridgeTheme.Apply(this,_primaryAction);
        if(!SystemInformation.HighContrast)
        {
            add.Padding=Padding.Empty;
            _firstReceiverAction.Primary=true;
            _applyLayoutButton.Primary=true;
            side.BackColor=ScreenBridgeTheme.Sidebar;
            receiverNavHeader.BackColor=receiverNavTitle.BackColor=Color.Transparent;
            emptyTitle.BackColor=emptyHint.BackColor=Color.Transparent;
            emptyHint.ForeColor=ScreenBridgeTheme.Muted;
            _receiverSummary.ForeColor=ScreenBridgeTheme.Muted;
            _planState.ForeColor=ScreenBridgeTheme.Accent;
            _planHint.ForeColor=_emptyDisplays.ForeColor=ScreenBridgeTheme.Muted;
            brandText.BackColor=brand.BackColor=side.BackColor;
            _outputList.ColumnHeadersDefaultCellStyle.BackColor=ScreenBridgeTheme.Panel;
            _outputList.ColumnHeadersDefaultCellStyle.ForeColor=ScreenBridgeTheme.Muted;
            _outputList.Columns[1].DefaultCellStyle.WrapMode=DataGridViewTriState.True;
            _outputList.Columns[3].DefaultCellStyle.WrapMode=DataGridViewTriState.True;
            _receiverNavigation.BackColor=side.BackColor;
            foreach(var control in new Control[]{_signIn,_followPower,_planState,_planSummary,_planHint,_receiverTitle,_receiverSummary,planHeader,planHeader.GetControlFromPosition(0,0)!})
                control.BackColor=Color.Transparent;
            _planScreens.ForeColor=ScreenBridgeTheme.TagInk;
            _planLayoutDivider.BackColor=ScreenBridgeTheme.SubtleDivider;
            _jumpToLayoutButton.Selected=true;
            brandText.Controls[0].BackColor=brandText.Controls[1].BackColor=side.BackColor;
            displaysHeader.BackColor=displaysTitle.BackColor=batchActions.BackColor=Color.Transparent;
            _emptyDisplays.BackColor=Color.Transparent;
            _unifiedTableHint.BackColor=Color.Transparent;
            _unifiedTableHint.ForeColor=ScreenBridgeTheme.Muted;
            _displayDetails.ForeColor=ScreenBridgeTheme.Muted;
        }
        AutoScaleDimensions=new SizeF(96f,96f);
        AutoScaleMode=AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();
        _outputList.ApplyDpiMetrics();
        ApplyDashboardDpiMetrics();
        ResponsiveLayout();
    }

    int ScaleWidth(int logical)=>LogicalToDeviceUnits(logical);
    static FlowLayoutPanel Stack(FlowDirection direction=FlowDirection.TopDown)=>new() { AutoSize=true, FlowDirection=direction, WrapContents=false, Margin=Padding.Empty };
    void Bind(Control control,string zh,string en)=>_translate.Add(()=>control.Text=UiLanguage.Text(zh,en));
    Label SectionTitle(string zh,string en)
    {
        var label=new Label { AutoSize=true, Font=new Font(Font,FontStyle.Bold), Margin=new Padding(0,1,0,7) };
        var titleFont=label.Font;
        label.Disposed+=(_,_)=>titleFont.Dispose();
        Bind(label,zh,en);
        return label;
    }
    Button ActionButton(string zh,string en,Func<Task> action)
    {
        var button=new RoundedButton { AutoSize=true };
        WireAction(button,zh,en,action);
        return button;
    }
    void WireAction(Button button,string zh,string en,Func<Task> action)
    {
        Bind(button,zh,en);
        button.Click+=async (_,_)=>await Act(action,userAction:true);
        _actionButtons.Add(button);
    }

    void BuildSettings()
    {
        _settingsWindow=new Form { Name="SettingsWindow", Icon=BrandIcon, Font=Font,
            StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(660,736), MinimumSize=new Size(560,520),
            ShowInTaskbar=false, MinimizeBox=false, MaximizeBox=false };
        _settingsWindow.SuspendLayout();
        _settingsWindow.HandleCreated+=(_,_)=>WindowChrome.Apply(_settingsWindow);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(18,14,18,14), ColumnCount=1, RowCount=3 };
        layout.ColumnStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        _settingsWindow.Controls.Add(layout);

        var menu=Stack(FlowDirection.LeftToRight);
        var generalTab=new RoundedButton { Name="GeneralSettingsTab", AutoSize=true, Margin=new Padding(0,0,8,0), MinimumSize=new Size(0,34) };
        var deviceTab=new RoundedButton { Name="DeviceSettingsTab", AutoSize=true, Margin=new Padding(0,0,8,0), MinimumSize=new Size(0,34) };
        var updateTab=new RoundedButton { Name="UpdateSettingsTab", AutoSize=true, Margin=Padding.Empty, MinimumSize=new Size(0,34) };
        _updateSettingsTab=updateTab;
        Bind(generalTab,"常规","General");
        Bind(deviceTab,"设备与诊断","Device and diagnostics");
        Bind(updateTab,"软件更新","Updates");
        menu.Controls.AddRange([generalTab,deviceTab,updateTab]);
        menu.Margin=new Padding(0,0,0,14);
        layout.Controls.Add(menu,0,0);

        var pages=new Panel { Dock=DockStyle.Fill, Margin=Padding.Empty, AutoScroll=true };
        pages.HandleCreated+=(_,_)=>WindowChrome.ApplyDarkScrollbars(pages);
        layout.Controls.Add(pages,0,1);

        var general=new TableLayoutPanel { Name="GeneralSettingsPage", Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=Padding.Empty, Margin=Padding.Empty };
        general.ColumnStyles.Add(new(SizeType.Percent,100));
        var languageCard=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(18,16,18,18), Margin=Padding.Empty, HighlightColor=ScreenBridgeTheme.PanelRaised };
        languageCard.ColumnStyles.Add(new(SizeType.Percent,100));
        var languageHeading=SectionTitle("界面语言","Interface language");
        var languageDesc=new Label { AutoSize=true, Margin=new Padding(0,0,0,12) };
        Bind(languageDesc,"切换后立即生效，并自动保存在本机设置中。","Changes apply immediately and are saved on this computer.");
        var languages=Stack(FlowDirection.LeftToRight);
        languages.Margin=Padding.Empty;
        var chinese=new RoundedButton { Name="LanguageChinese", Text="简体中文", AutoSize=true, Margin=new Padding(0,0,10,0), MinimumSize=new Size(104,36) };
        var english=new RoundedButton { Name="LanguageEnglish", Text="English", AutoSize=true, Margin=Padding.Empty, MinimumSize=new Size(104,36) };
        languages.Controls.AddRange([chinese,english]);
        chinese.Click+=(_,_)=>ChangeLanguage("zh-CN");
        english.Click+=(_,_)=>ChangeLanguage("en");
        _translate.Add(()=>{
            UpdateSettingsChoice(chinese,Current=="zh-CN");
            UpdateSettingsChoice(english,Current=="en");
        });
        languageCard.Controls.Add(languageHeading,0,0);
        languageCard.Controls.Add(languageDesc,0,1);
        languageCard.Controls.Add(languages,0,2);
        languageCard.SizeChanged+=(_,_)=>languageDesc.MaximumSize=new Size(Math.Max(1,languageCard.ClientSize.Width-languageCard.Padding.Horizontal),0);
        general.Controls.Add(languageCard,0,0);
        general.Controls.Add(BuildDesktopIntegrationCard(),0,1);

        _advanced=new TableLayoutPanel { Name="DeviceSettingsPage", Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=Padding.Empty, Margin=Padding.Empty };
        _advanced.ColumnStyles.Add(new(SizeType.Percent,100));
        BuildAdvanced();
        _advanced.Controls.Add(BuildReceiverTouchAccess());

        var updatesPage=new TableLayoutPanel { Name="UpdateSettingsPage", Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=Padding.Empty, Margin=Padding.Empty };
        updatesPage.ColumnStyles.Add(new(SizeType.Percent,100));
        var clientUpdateCard=BuildClientUpdateCard();
        clientUpdateCard.Margin=new Padding(0,0,0,12);
        var receiverUpdateCard=BuildReceiverUpdateCard();
        receiverUpdateCard.Margin=Padding.Empty;
        updatesPage.Controls.Add(clientUpdateCard,0,0);
        updatesPage.Controls.Add(receiverUpdateCard,0,1);

        pages.Controls.Add(updatesPage);
        pages.Controls.Add(_advanced);
        pages.Controls.Add(general);

        var footer=new TableLayoutPanel { AutoSize=true, Dock=DockStyle.Top, ColumnCount=1, Margin=new Padding(0,12,0,0) };
        footer.ColumnStyles.Add(new(SizeType.Percent,100));
        _settingsStatus=new Label { AutoSize=true, Anchor=AnchorStyles.Left, Margin=new Padding(0,0,0,8), Visible=false };
        var close=new RoundedButton { Name="CloseSettings", AutoSize=true, DialogResult=DialogResult.Cancel, MinimumSize=new Size(88,36) };
        Bind(close,"完成","Done");
        close.Anchor=AnchorStyles.Right;
        footer.Controls.Add(_settingsStatus,0,0);
        footer.Controls.Add(close,0,1);
        footer.SizeChanged+=(_,_)=>_settingsStatus.MaximumSize=new Size(Math.Max(1,footer.ClientSize.Width-_settingsStatus.Margin.Horizontal),0);
        _settingsStatus.TextChanged+=(_,_)=>_settingsStatus.Visible=_settingsStatus.Text.Length!=0;
        layout.Controls.Add(footer,0,2);
        _settingsWindow.CancelButton=close;
        Bind(_settingsWindow,"屏桥设置","ScreenBridge settings");

        var activeTab=0;
        void ShowSettingsPage(int tab)
        {
            activeTab=tab;
            general.Visible=tab==0;
            _advanced.Visible=tab==1;
            updatesPage.Visible=tab==2;
            if(tab==1)_advanced.PerformLayout();
            if(tab==2)OnUpdatesTabOpened();
            UpdateSettingsChoice(generalTab,tab==0);
            UpdateSettingsChoice(deviceTab,tab==1);
            UpdateSettingsChoice(updateTab,tab==2);
            pages.AutoScrollPosition=Point.Empty;
            var activeButton=tab==0?generalTab:tab==1?deviceTab:updateTab;
            if(_settingsWindow.Visible&&activeButton.CanFocus)activeButton.Focus();
        }
        generalTab.Click+=(_,_)=>ShowSettingsPage(0);
        deviceTab.Click+=(_,_)=>ShowSettingsPage(1);
        updateTab.Click+=(_,_)=>ShowSettingsPage(2);
        LinkSettingsChoices(generalTab,deviceTab,updateTab);
        LinkSettingsChoices(chinese,english);
        UpdateSettingsChoice(chinese,Current=="zh-CN");
        UpdateSettingsChoice(english,Current=="en");
        _translate.Add(()=>{
            UpdateSettingsChoice(generalTab,activeTab==0);
            UpdateSettingsChoice(deviceTab,activeTab==1);
            UpdateSettingsChoice(updateTab,activeTab==2);
        });

        ScreenBridgeTheme.Apply(_settingsWindow,_primaryAction);
        if(!SystemInformation.HighContrast)
        {
            languageDesc.ForeColor=ScreenBridgeTheme.Muted;
            _settingsStatus.ForeColor=ScreenBridgeTheme.Warning;
            _hostStatus.ForeColor=ScreenBridgeTheme.SecondaryInk;
            _dpi.ForeColor=ScreenBridgeTheme.SecondaryInk;
            _idleLabel.ForeColor=ScreenBridgeTheme.SecondaryInk;
            foreach(var divider in Children(pages).Where(c=>c.Tag is "SettingsDivider"))
                divider.BackColor=ScreenBridgeTheme.SubtleDivider;
            foreach(var helper in Children(pages).OfType<Label>().Where(c=>c.Tag is "SettingsHint"))
                helper.ForeColor=ScreenBridgeTheme.Muted;
            foreach(var fieldLabel in Children(pages).OfType<Label>().Where(c=>c.Tag is "SettingsFieldLabel"))
                fieldLabel.ForeColor=ScreenBridgeTheme.SecondaryInk;
        }
        ShowSettingsPage(0);
        void FitSettingsWindow(Control anchor,bool clampLocation)
        {
            WindowChrome.Apply(_settingsWindow);
            WindowChrome.ApplyDarkScrollbars(pages);
            WindowChrome.ClampToWorkingArea(_settingsWindow,anchor,new Size(660,736),new Size(560,520),resizeToPreferred:true,clampLocation:clampLocation);
        }
        _settingsWindow.DpiChanged+=(_,_)=>FitSettingsWindow(_settingsWindow,clampLocation:false);
        _settingsWindow.ResizeEnd+=(_,_)=>FitSettingsWindow(_settingsWindow,clampLocation:true);
        _settingsWindow.Shown+=(_,_)=>FitSettingsWindow(this,clampLocation:true);
        _settingsWindow.VisibleChanged+=(_,_)=>{
            if(!_settingsWindow.Visible)return;
            if(_settingsWindow.WindowState==FormWindowState.Normal&&IsHandleCreated)
            {
                var work=Screen.FromControl(this).WorkingArea;
                var left=Left+(Width-_settingsWindow.Width)/2;
                var top=Top+(Height-_settingsWindow.Height)/2;
                _settingsWindow.Location=new Point(
                    Math.Clamp(left,work.Left,Math.Max(work.Left,work.Right-_settingsWindow.Width)),
                    Math.Clamp(top,work.Top,Math.Max(work.Top,work.Bottom-_settingsWindow.Height)));
            }
            FitSettingsWindow(this,clampLocation:true);
        };
        _settingsWindow.AutoScaleDimensions=new SizeF(96f,96f);
        _settingsWindow.AutoScaleMode=AutoScaleMode.Dpi;
        _settingsWindow.ResumeLayout(false);
        _settingsWindow.PerformLayout();
    }

    static IEnumerable<Control> Children(Control parent)
    {
        foreach(Control child in parent.Controls)
        {
            yield return child;
            foreach(var nested in Children(child))yield return nested;
        }
    }

    static Panel SettingsDivider() => new() { Tag="SettingsDivider", Dock=DockStyle.Top, Height=1, Margin=new Padding(0,8,0,8) };

    static void LinkSettingsChoices(params Button[] choices)
    {
        if(choices.Length<2)return;
        void MakeArrowAnInput(object? sender,PreviewKeyDownEventArgs e)
        {
            if(e.KeyData is Keys.Left or Keys.Right or Keys.Home or Keys.End)e.IsInputKey=true;
        }
        void Choose(object? sender,KeyEventArgs e)
        {
            if(e.KeyData is not (Keys.Left or Keys.Right or Keys.Home or Keys.End)||sender is not Button current)return;
            var available=choices.Where(button=>button.Visible&&button.Enabled).ToArray();
            if(available.Length<2)return;
            var idx=Array.IndexOf(available,current);
            if(idx<0)return;
            var next=e.KeyData switch
            {
                Keys.Home=>available[0],
                Keys.End=>available[^1],
                Keys.Right=>available[(idx+1)%available.Length],
                _=>available[(idx-1+available.Length)%available.Length]
            };
            next.Focus();
            next.PerformClick();
            e.SuppressKeyPress=true;
        }
        foreach(var button in choices)
        {
            button.PreviewKeyDown+=MakeArrowAnInput;
            button.KeyDown+=Choose;
        }
    }

    void OpenSettings()
    {
        if(_settingsWindow.Visible)return;
        _settingsStatus.Text="";
        HydrateCachedRelease();
        UpdateSettingsReceiver(_client?.Address.ToString());
        RefreshUpdateUi(reloadPending:true);
        try { _settingsWindow.ShowDialog(this); }
        finally { if(!IsDisposed&&Controls.Find("OpenSettings",true).FirstOrDefault() is {CanFocus:true} entry)entry.Focus(); }
    }

    void ChangeLanguage(string language)
    {
        if(_userBusy||Current==language)return;
        try
        {
            Directory.CreateDirectory(_settingsFolder);
            File.WriteAllText(_languagePath,language);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        {
            SetStatus(()=>UiLanguage.Text("无法保存语言设置。","Could not save the language preference."));
            _settingsStatus.Text=_status.Text;
            return;
        }
        Current=language;
        _settingsStatus.Text="";
        ApplyLanguage();
        UpdateSettingsReceiver(_client?.Address.ToString());
    }

    static void UpdateSettingsChoice(RoundedButton button,bool selected)
    {
        button.Selected=selected;
        button.AccessibleName=selected?button.Text+UiLanguage.Text("，当前选项",", current choice"):button.Text;
        if(SystemInformation.HighContrast)
        {
            button.FlatStyle=FlatStyle.Flat;
            button.BackColor=selected?SystemColors.Highlight:SystemColors.ButtonFace;
            button.ForeColor=selected?SystemColors.HighlightText:SystemColors.ControlText;
        }
        else
        {
            button.FlatStyle=FlatStyle.Flat;
            button.FlatAppearance.BorderSize=0;
            button.BackColor=Color.Transparent;
            button.ForeColor=ScreenBridgeTheme.Ink;
        }
    }

    void UpdateSettingsReceiver(string? address)
    {
        _settingsReceiver.Text=address is null?UiLanguage.Text("未选择接收端","No receiver selected"):
            UiLanguage.Text($"当前接收端 · {address}",$"Receiver · {address}");
        if(!SystemInformation.HighContrast)
        {
            _settingsReceiver.FillColor=address is null?ScreenBridgeTheme.NeutralFill:ScreenBridgeTheme.LiveFill;
            _settingsReceiver.ForeColor=address is null?ScreenBridgeTheme.Muted:ScreenBridgeTheme.LiveInk;
        }
        foreach(var control in _receiverSettings)control.Enabled=address is not null&&!_userBusy;
        RefreshUpdateUi();
    }

    void BuildAdvanced()
    {
        // Card 1: Display & Mode
        var displayCard=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(16,12,16,12), Margin=new Padding(0,0,0,10) };
        displayCard.ColumnStyles.Add(new(SizeType.Percent,100));

        var displayHeader=new TableLayoutPanel { Dock=DockStyle.Top, AutoSize=true, ColumnCount=2, Margin=new Padding(0,0,0,8) };
        displayHeader.ColumnStyles.Add(new(SizeType.Percent,100));
        displayHeader.ColumnStyles.Add(new(SizeType.AutoSize));
        var displayTitle=SectionTitle("显示与模式","Display and mode");
        displayTitle.Margin=new Padding(0,2,0,0);
        _settingsReceiver=new RoundedLabel { AutoSize=true, TextAlign=ContentAlignment.MiddleCenter, Padding=new Padding(10,4,10,4), Margin=Padding.Empty, Anchor=AnchorStyles.Right };
        displayHeader.Controls.Add(displayTitle,0,0);
        displayHeader.Controls.Add(_settingsReceiver,1,0);
        displayCard.Controls.Add(displayHeader,0,0);

        var modeRow=new FlowLayoutPanel { Dock=DockStyle.Top, AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink, FlowDirection=FlowDirection.LeftToRight, WrapContents=false, Margin=new Padding(0,0,0,6) };
        var modeLabel=new Label { Tag="SettingsFieldLabel", AutoSize=true, Anchor=AnchorStyles.Left, Margin=new Padding(0,0,10,0) };
        Bind(modeLabel,"显示方式","Display mode");
        _layoutMode.Name="DisplayMode";
        _layoutMode.Width=220;
        _layoutMode.Anchor=AnchorStyles.Left;
        _layoutMode.Margin=Padding.Empty;
        _translate.Add(()=>{
            var previous=Math.Max(0,_layoutMode.SelectedIndex);
            _layoutMode.Items.Clear();
            _layoutMode.Items.AddRange([UiLanguage.Text("扩展桌面","Extend desktop"),UiLanguage.Text("复制主屏","Mirror primary")]);
            _layoutMode.SelectedIndex=previous;
        });
        _layoutMode.SelectedIndexChanged+=(_,_)=>{UpdateProfiles();UpdateOutputList();};
        modeRow.Controls.AddRange([modeLabel,_layoutMode]);
        displayCard.Controls.Add(modeRow,0,1);
        _receiverSettings.Add(_layoutMode);

        var perfRow=new FlowLayoutPanel { Dock=DockStyle.Top, AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink, FlowDirection=FlowDirection.LeftToRight, WrapContents=false, Margin=new Padding(0,0,0,6) };
        var perfLabel=new Label { Tag="SettingsFieldLabel", AutoSize=true, Anchor=AnchorStyles.Left, Margin=new Padding(0,0,10,0) };
        Bind(perfLabel,"性能与画质","Performance");
        var perfCombo=new DarkComboBox { Name="PerformanceMode", DropDownStyle=ComboBoxStyle.DropDownList, Width=300, Anchor=AnchorStyles.Left, Margin=Padding.Empty };
        var loadingPerf=false;
        _translate.Add(()=>{
            loadingPerf=true;
            try
            {
                var currentPerf=StreamingPerformanceStore.Read(_settingsFolder);
                perfCombo.Items.Clear();
                perfCombo.Items.AddRange([
                    UiLanguage.Text("均衡（推荐 · 静止降帧）","Balanced (recommended · idle drop)"),
                    UiLanguage.Text("极速低延迟（去垂直同步 · 有线推荐）","Ultra-low latency (no VSync · wired)"),
                    UiLanguage.Text("文字锐利（Win64 4:4:4 · 自动回退）","Sharp text (Win64 4:4:4 · auto fallback)")
                ]);
                perfCombo.SelectedIndex=currentPerf switch
                {
                    StreamingPerformanceMode.LowLatency=>1,
                    StreamingPerformanceMode.SharpText=>2,
                    _=>0
                };
            }
            finally { loadingPerf=false; }
        });
        perfCombo.SelectedIndexChanged+=(_,_)=>{
            if(loadingPerf||perfCombo.SelectedIndex<0)return;
            var next=perfCombo.SelectedIndex switch
            {
                1=>StreamingPerformanceMode.LowLatency,
                2=>StreamingPerformanceMode.SharpText,
                _=>StreamingPerformanceMode.Balanced
            };
            try
            {
                StreamingPerformanceStore.Save(_settingsFolder,next);
                SetStatus(()=>UiLanguage.Text("性能与画质档位已保存，将在下次连接或重连时生效。","Performance mode saved. Applies on next connect or reconnect."));
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                SetStatus(()=>UiLanguage.Text("无法保存性能档位设置。","Could not save performance mode."));
            }
        };
        perfRow.Controls.AddRange([perfLabel,perfCombo]);
        displayCard.Controls.Add(perfRow,0,2);

        Bind(_experimental,"启用 75 Hz 高刷新率模式（2K / 4K 60 Hz 已默认支持）","Enable 75 Hz refresh rate modes (2K / 4K 60 Hz enabled by default)");
        _experimental.CheckedChanged+=(_,_)=>{UpdateProfiles();if(!_renderingOutputs)ChangePreferences(p=>p with {Experimental=_experimental.Checked});};
        _experimental.Dock=DockStyle.Top;
        _experimental.MinimumSize=new Size(0,34);
        _experimental.Margin=new Padding(0,4,0,2);
        displayCard.Controls.Add(_experimental,0,3);
        _receiverSettings.Add(_experimental);

        displayCard.Controls.Add(SettingsDivider(),0,4);
        displayCard.Controls.Add(_hostStatus,0,5);
        _dpi.Visible=_dpi.Text.Length!=0;
        _dpi.TextChanged+=(_,_)=>_dpi.Visible=_dpi.Text.Length!=0;
        displayCard.Controls.Add(_dpi,0,6);
        displayCard.SizeChanged+=(_,_)=>{
            var w=Math.Max(1,displayCard.ClientSize.Width-displayCard.Padding.Horizontal);
            _hostStatus.MaximumSize=new Size(w,0);
            _dpi.MaximumSize=new Size(w,0);
        };
        _advanced.Controls.Add(displayCard,0,0);

        // Card 2: Receiver Power
        _settingsPowerCard=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(16,12,16,12), Margin=new Padding(0,0,0,10) };
        _settingsPowerCard.ColumnStyles.Add(new(SizeType.Percent,100));
        var powerTitle=SectionTitle("接收端电源","Receiver display power");
        var powerHint=new Label { Tag="SettingsHint", AutoSize=true, Margin=new Padding(0,0,0,8) };
        Bind(powerHint,"无活动串流时，接收端等待页按此时间进入待机；重新连接时自动唤醒。","Idle timeout before the receiver standby screen sleeps. Reconnecting wakes it automatically.");
        var powerRow=new FlowLayoutPanel { Dock=DockStyle.Top, AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink, FlowDirection=FlowDirection.LeftToRight, WrapContents=true, Margin=Padding.Empty };
        _idleLabel.Anchor=AnchorStyles.Left;
        _idleLabel.Margin=new Padding(0,0,10,0);
        _idleTimeout.Anchor=AnchorStyles.Left;
        _idleTimeout.Margin=new Padding(0,0,10,0);
        var wakeBtn=(RoundedButton)ActionButton("唤醒屏幕","Wake screen",async()=>{await Client.WakeDisplay();await RefreshBox();});
        wakeBtn.Anchor=AnchorStyles.Left;
        wakeBtn.Margin=Padding.Empty;
        wakeBtn.MinimumSize=new Size(0,32);
        powerRow.Controls.AddRange([_idleLabel,_idleTimeout,wakeBtn]);
        _settingsPowerCard.Controls.Add(powerTitle,0,0);
        _settingsPowerCard.Controls.Add(powerHint,0,1);
        _settingsPowerCard.Controls.Add(powerRow,0,2);
        _settingsPowerCard.SizeChanged+=(_,_)=>powerHint.MaximumSize=new Size(Math.Max(1,_settingsPowerCard.ClientSize.Width-_settingsPowerCard.Padding.Horizontal),0);
        _advanced.Controls.Add(_settingsPowerCard,0,1);
        _receiverSettings.Add(powerRow);
        _idleTimeout.SelectionChangeCommitted+=async (_,_)=>{
            if(_loadingIdle||_idleTimeout.SelectedIndex<0)return;
            var seconds=IdleOptions[_idleTimeout.SelectedIndex];
            await Act(async()=>{await Client.SetIdleTimeout(seconds);await RefreshBox();},userAction:true);
            if(!IsDisposed)UpdatePowerOptions();
        };

        // Card 3: Windows Tools & Diagnostics + Danger Zone
        var toolsCard=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(16,12,16,12), Margin=Padding.Empty };
        toolsCard.ColumnStyles.Add(new(SizeType.Percent,100));
        toolsCard.Controls.Add(SectionTitle("Windows 环境与诊断","Windows setup and diagnostics"),0,0);

        var actions=new FlowLayoutPanel { AutoSize=true, Dock=DockStyle.Top, Margin=new Padding(0,2,0,0) };
        RoundedButton ToolBtn(string zh,string en,Func<Task> action,string? name=null)
        {
            var btn=(RoundedButton)ActionButton(zh,en,action);
            if(name is not null)btn.Name=name;
            btn.Margin=new Padding(0,0,8,6);
            btn.MinimumSize=new Size(0,32);
            return btn;
        }
        actions.Controls.Add(ToolBtn("Windows 显示设置","Windows display settings",()=>OpenPage("ms-settings:display")));
        actions.Controls.Add(ToolBtn("召回窗口","Bring back windows",()=>{
            var count=WindowsDisplay.FindVirtualDisplays().Sum(WindowsDisplay.Recall);
            SetStatus(()=>UiLanguage.Text($"已召回 {count} 个窗口。",$"Windows brought back: {count}."));
            return Task.CompletedTask;
        }));
        actions.Controls.Add(ToolBtn("一键准备 Windows","Prepare Windows",()=>PrepareWindows(SelectedLayout,installDriver:true),"PrepareWindows"));
        var pair=ToolBtn("视频配对","Pair video",()=>PairVideo());
        actions.Controls.Add(pair);
        _receiverSettings.Add(pair);
        actions.Controls.Add(ToolBtn("串流日志","Streaming log",()=>{
            var log=_multi.LatestLogPath()??(File.Exists(_capture.LogPath)?_capture.LogPath:null);
            return log is null ? throw new InvalidOperationException(UiLanguage.Text("尚无串流日志。","No streaming log exists yet.")) : OpenPage(log);
        }));
        if(SetupPayload.Bundled)actions.Controls.Add(ToolBtn("允许专用网络连接","Allow private LAN",async()=>{
            await _setup.AllowNetwork(_multi.CapturePaths());
            SetStatus(()=>UiLanguage.Text("已允许专用局域网串流。","Streaming is allowed on private local networks."));
        }));
        toolsCard.Controls.Add(actions,0,1);

        toolsCard.Controls.Add(SettingsDivider(),0,2);

        var dangerRow=new TableLayoutPanel { Dock=DockStyle.Top, AutoSize=true, ColumnCount=2, Margin=Padding.Empty };
        dangerRow.ColumnStyles.Add(new(SizeType.Percent,100));
        dangerRow.ColumnStyles.Add(new(SizeType.AutoSize));
        var dangerHint=new Label { Tag="SettingsHint", AutoSize=true, Anchor=AnchorStyles.Left, Margin=new Padding(0,4,12,0) };
        Bind(dangerHint,"删除当前接收端、撤销配对授权，并清理本机保存的配置与空闲虚拟屏（离线时也可清理）。","Remove the selected receiver, revoke pairing access, and clean up saved settings and unused virtual displays.");
        var unpair=new RoundedButton { Name="SettingsRemoveReceiver", AutoSize=true, Danger=true, Margin=Padding.Empty, MinimumSize=new Size(96,34), Anchor=AnchorStyles.Right };
        Bind(unpair,"删除接收端","Remove receiver");
        unpair.Click+=async (_,_)=>{ if(_client is { } c) await PromptRemoveReceiver(c.Address.ToString()); };
        _actionButtons.Add(unpair);
        dangerRow.Controls.Add(dangerHint,0,0);
        dangerRow.Controls.Add(unpair,1,0);
        dangerRow.Layout+=(_,_)=>dangerHint.MaximumSize=new Size(Math.Max(1,dangerRow.ClientSize.Width-unpair.Width-dangerHint.Margin.Horizontal-unpair.Margin.Horizontal-dangerRow.LogicalToDeviceUnits(4)),0);
        toolsCard.Controls.Add(dangerRow,0,3);
        _receiverSettings.Add(unpair);

        _advanced.Controls.Add(toolsCard,0,2);
    }

    void SizeReceiverButtons()
    {
        if(_sizingReceiverButtons||_receiverButtons.Count==0)return;
        var width=_receiverNavigation.ClientSize.Width;
        if(width<=0)return;
        var gap=_receiverNavigation.VerticalScroll.Visible?ScaleWidth(4):0;
        var target=Math.Max(1,width-gap);
        var height=ScaleWidth(54);
        var margin=new Padding(0,0,0,ScaleWidth(6));
        var padding=new Padding(ScaleWidth(12),ScaleWidth(5),ScaleWidth(12),ScaleWidth(5));
        var changed=false;
        foreach(var button in _receiverButtons.Values)
        {
            if(button.Width!=target||button.Height!=height||button.Margin!=margin||button.Padding!=padding){changed=true;break;}
        }
        if(!changed)return;
        _sizingReceiverButtons=true;
        _receiverNavigation.SuspendLayout();
        try
        {
            foreach(var button in _receiverButtons.Values)
            {
                if(button.Width!=target||button.Height!=height)button.Size=new Size(target,height);
                if(button.Margin!=margin)button.Margin=margin;
                if(button.Padding!=padding)button.Padding=padding;
            }
        }
        finally
        {
            _receiverNavigation.ResumeLayout(false);
            _sizingReceiverButtons=false;
        }
    }

    string? _lastReceiverPickerSignature;

    void UpdateReceiverPicker()
    {
        var orderedAddresses = _pairedReceivers.Keys.Order(StringComparer.Ordinal).ToArray();
        var entries = new (string Address, string Text, string AccessibleName, bool Selected)[orderedAddresses.Length];
        var sig = new System.Text.StringBuilder(256);
        sig.Append((int)_activeView).Append('|').Append(_receiverFilter).Append('|').Append(_userBusy ? '1' : '0').Append('|').Append(UiLanguage.Current);
        for (var i = 0; i < orderedAddresses.Length; i++)
        {
            var address = orderedAddresses[i];
            var selected = _activeView == DashboardView.Receiver && _receiverFilter == address;
            var ctrl = _outputControllers[address];
            var active = ctrl.Requested || (_desiredConnection && _client?.Address.ToString() == address);
            var platform = PlatformTagFor(address);
            var inv = _inventories.GetValueOrDefault(address);
            var dispCount = inv?.Displays?.Count(d => d.Modes is { Length: > 0 }) ?? 0;
            var runningCount = ctrl.ActiveOutputs().Count;
            var status = _repairReasons.ContainsKey(address) ? UiLanguage.Text("需重新配对", "Re-pair needed") :
                _offlineReceivers.Contains(address) ? UiLanguage.Text("离线", "Offline") :
                inv?.Usage == "busy" ? UiLanguage.Text("使用中", "In use") :
                active ? (dispCount > 0 ? UiLanguage.Text($"扩展中 {Math.Max(1, runningCount)}/{dispCount}", $"Extending {Math.Max(1, runningCount)}/{dispCount}") : UiLanguage.Text("扩展桌面", "Extending")) :
                inv is not null ? (dispCount > 0 ? UiLanguage.Text($"在线 {dispCount}/{dispCount}", $"Online {dispCount}/{dispCount}") : UiLanguage.Text("在线", "Online")) :
                UiLanguage.Text("已配对", "Paired");
            var label = $"{address}\n{platform} · {status}";
            entries[i] = (address, label, $"{address}, {platform}, {status}", selected);
            sig.Append(';').Append(address).Append('=').Append(label).Append(':').Append(selected ? '1' : '0');
        }
        if(_openAllDisplaysButton is not null)_openAllDisplaysButton.Selected=_activeView==DashboardView.Receiver&&_receiverFilter is null;
        if(_openDisplayLayoutButton is not null)_openDisplayLayoutButton.Selected=_activeView==DashboardView.DisplayLayout;

        var nextSig = sig.ToString();
        if (string.Equals(nextSig, _lastReceiverPickerSignature, StringComparison.Ordinal) &&
            _receiverButtons.Count == orderedAddresses.Length)
        {
            return;
        }
        _lastReceiverPickerSignature = nextSig;

        var structureChanged = false;
        _receiverNavigation.SuspendLayout();
        try
        {
            foreach(var address in _receiverButtons.Keys.Except(_pairedReceivers.Keys).ToArray())
            {
                _receiverButtons[address].Dispose();
                _receiverButtons.Remove(address);
                structureChanged = true;
            }
            foreach(var entry in entries)
            {
                var address = entry.Address;
                if(!_receiverButtons.TryGetValue(address,out var button))
                {
                    var initWidth=_receiverNavigation.ClientSize.Width>0?_receiverNavigation.ClientSize.Width:ScaleWidth(182);
                    button=new RoundedButton { Width=Math.Max(1,initWidth), Height=ScaleWidth(54), TextAlign=ContentAlignment.MiddleLeft, Margin=new Padding(0,0,0,ScaleWidth(6)) };
                    ScreenBridgeTheme.Apply(button,_primaryAction);
                    var targetAddress=address;
                    button.Click+=async (_,_)=>{if(!_userBusy)await Act(()=>OpenReceiver(targetAddress),userAction:true);};
                    var menu=new ContextMenuStrip();
                    ScreenBridgeTheme.Apply(menu);
                    var selectItem=new ToolStripMenuItem();
                    selectItem.Click+=async (_,_)=>{if(!_userBusy)await Act(()=>OpenReceiver(targetAddress),userAction:true);};
                    var showAllItem=new ToolStripMenuItem();
                    showAllItem.Click+=(_,_)=>{
                        if(!_userBusy)
                        {
                            _receiverFilter=null;
                            SwitchView(DashboardView.Receiver);
                            UpdateOutputList();
                        }
                    };
                    var disconnectItem=new ToolStripMenuItem();
                    disconnectItem.Click+=async (_,_)=>{if(!_userBusy&&_connectCancellation is null)await Act(()=>DisconnectSingleReceiverAndRefreshAsync(targetAddress),userAction:true);};
                    var splitItem=new ToolStripMenuItem();
                    splitItem.Click+=async (_,_)=>{if(!_userBusy&&_connectCancellation is null)await Act(()=>ShowSplitLayout(targetAddress),userAction:true);};
                    var repairItem=new ToolStripMenuItem();
                    repairItem.Click+=async (_,_)=>{if(!_userBusy&&_connectCancellation is null)await Act(()=>ShowAddReceiver(targetAddress),userAction:true);};
                    var removeItem=new ToolStripMenuItem { Tag="Danger" };
                    removeItem.Click+=async (_,_)=>await PromptRemoveReceiver(targetAddress);
                    menu.Items.Add(selectItem);
                    menu.Items.Add(showAllItem);
                    menu.Items.Add(disconnectItem);
                    menu.Items.Add(splitItem);
                    menu.Items.Add(repairItem);
                    menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add(removeItem);
                    menu.Opening+=(_,_)=>{
                        var busy=_userBusy||_connectCancellation is not null;
                        selectItem.Text=UiLanguage.Text("筛选此接收端","Filter to this receiver");
                        selectItem.Enabled=!busy&&_receiverFilter!=targetAddress;
                        showAllItem.Text=UiLanguage.Text("查看全部显示器","Show all displays");
                        showAllItem.Enabled=!busy&&_receiverFilter is not null;
                        disconnectItem.Text=UiLanguage.Text("断开此设备","Disconnect this receiver");
                        disconnectItem.Enabled=!busy&&(_outputControllers.GetValueOrDefault(targetAddress)?.Requested==true||_resumePending.Contains(targetAddress)||(_desiredConnection&&_client?.Address.ToString()==targetAddress));
                        splitItem.Text=UiLanguage.Text("显示拆分…","Display split…");
                        splitItem.Enabled=!busy&&CanPlanSplit(targetAddress);
                        repairItem.Text=UiLanguage.Text("重新配对…","Re-pair…");
                        repairItem.Enabled=!busy;
                        removeItem.Text=UiLanguage.Text("删除接收端…","Remove receiver…");
                        removeItem.Enabled=!busy;
                    };
                    button.ContextMenuStrip=menu;
                    button.Disposed+=(_,_)=>menu.Dispose();
                    _receiverNavigation.Controls.Add(button);
                    _receiverButtons.Add(address,button);
                    structureChanged = true;
                }
                if (button.Text != entry.Text) button.Text = entry.Text;
                if (button.AccessibleName != entry.AccessibleName) button.AccessibleName = entry.AccessibleName;
                var enabled = !_userBusy;
                if (button.Enabled != enabled) button.Enabled = enabled;
                if (button.Selected != entry.Selected) button.Selected = entry.Selected;
            }
        }
        finally { _receiverNavigation.ResumeLayout(structureChanged); }
        if(_openAllDisplaysButton is not null)_openAllDisplaysButton.Selected=_activeView==DashboardView.Receiver&&_receiverFilter is null;
        if(_openDisplayLayoutButton is not null)_openDisplayLayoutButton.Selected=_activeView==DashboardView.DisplayLayout;
        if (structureChanged) SizeReceiverButtons();
    }

    async Task OpenReceiver(string address,bool toggleFilter=true)
    {
        SwitchView(DashboardView.Receiver);
        if(toggleFilter&&_receiverFilter==address)
        {
            _receiverFilter=null;
            UpdateOutputList();
            return;
        }
        _receiverFilter=address;
        if(address!=_client?.Address.ToString())
            SelectReceiver(address);
        UpdateOutputList();
        await RefreshSingleReceiverAsync(address,CancellationToken.None);
    }

    static string PlaybackExplanation(BoxStatus? status)
    {
        if(status is null)return Text("正在读取显示器…","Reading displays…");
        var active=status.Displays?.Where(display=>display.Active).ToArray()??[];
        var mode=active.FirstOrDefault(display=>display.Primary)?.Current;
        var blockers=status.PlaybackBlockers??[];
        if(blockers.Contains("PREVIEW_ANDROID_CONTROL_ONLY",StringComparer.Ordinal))
            return Text("Android 接收端已配对。此预览提供配对和显示器信息，串流播放正在开发。",
                "Android receiver paired. This preview provides pairing and display information. Streaming playback is in development.");
        if(blockers.Contains("PREVIEW_ANDROID_PLAYER_UNAVAILABLE",StringComparer.Ordinal))
            return Text("请在 Android 上打开等待页，并确认设备支持当前档位的 H.264 解码。",
                "Open the Android standby page and check H.264 decoder support for the current display mode.");
        if(blockers.Contains("PREVIEW_ANDROID_MODE_UNSUPPORTED",StringComparer.Ordinal))
            return Text("Android 播放预览支持 24–60 Hz、像素总数不超过 1920 × 1080 的显示模式。",
                "Android playback preview supports 24–60 Hz and up to 1920 × 1080 total pixels.");
        bool Blocked(string code,bool inferred=false)=>blockers.Contains(code,StringComparer.Ordinal)||blockers.Length==0&&inferred;
        var reasons=new List<string>();
        if(Blocked("PREVIEW_SINGLE_DISPLAY_REQUIRED",active.Length!=1))
            reasons.Add(Text($"预览版需要一块活动主屏，当前检测到 {active.Length} 块。",$"The preview needs one active primary display. Detected: {active.Length}."));
        if(Blocked("PREVIEW_PRIMARY_DISPLAY_REQUIRED",mode is null&&active.Length>0))
            reasons.Add(Text("未检测到活动主屏。","No active primary display was detected."));
        if(Blocked("PREVIEW_RESOLUTION_UNSUPPORTED",mode is { } size&&(size.Width<640||size.Height<480||Math.Max(size.Width,size.Height)>3840||Math.Min(size.Width,size.Height)>2160||(size.Width&1)!=0||(size.Height&1)!=0)))
            reasons.Add(Text($"主屏为 {mode?.Width} × {mode?.Height}，要求 640 × 480 至 3840 × 2160，宽高均为偶数。",
                $"The primary display is {mode?.Width} × {mode?.Height}. Use even dimensions from 640 × 480 to 3840 × 2160."));
        if(Blocked("PREVIEW_REFRESH_UNSUPPORTED",mode is { Rate: <24 or >75 }))
            reasons.Add(Text("预览版支持 24–75 Hz。","The preview supports 24–75 Hz."));
        if(Blocked("PREVIEW_PLAYER_UNAVAILABLE")||reasons.Count==0)
            reasons.Add(Text("请确认接收端播放器已就绪，并以播放模式运行。","Check that the receiver player is ready and playback mode is enabled."));
        return string.Join(" ",reasons);
    }

    void UpdateDashboard(List<UnifiedDisplayRow>? precomputedAllRows=null,Dictionary<string,ReceiverPreferences>? prefCache=null)
    {
        if(_receiverFilter is not null&&!_pairedReceivers.ContainsKey(_receiverFilter))
            _receiverFilter=null;
        prefCache??=SnapshotPreferences();
        var client=_client;
        var address=client?.Address.ToString();
        _receiverEmptyState.Visible=_pairedReceivers.Count==0;
        _displayWorkspace.Visible=_pairedReceivers.Count>0;
        UpdateSettingsReceiver(address);

        var allRows=precomputedAllRows??CollectUnifiedRows(addressFilter:null,prefCache);
        var totalDisplays=allRows.Count(r=>r.Display is not null);
        var onlineReceivers=_pairedReceivers.Keys.Count(a=>!_offlineReceivers.Contains(a)&&!_repairReasons.ContainsKey(a)&&_inventories.ContainsKey(a));
        var availableDisplays=allRows.Count(r=>r.Online&&!r.NeedsRepair&&!r.Busy&&!r.PlaybackBlocked&&r.Display is not null);

        if(_openAllDisplaysButton is not null)
        {
            var badgeCount=totalDisplays>0?totalDisplays:allRows.Count;
            _openAllDisplaysButton.Text=badgeCount>0
                ? UiLanguage.Text($"全部显示器 ({badgeCount})",$"All displays ({badgeCount})")
                : UiLanguage.Text("全部显示器","All displays");
        }

        if(IsAllDisplaysMode)
        {
            _splitDisplayAction.Visible=false;
            _receiverTitle.Text=_pairedReceivers.Count==0
                ? UiLanguage.Text("局域网扩展屏","LAN displays")
                : UiLanguage.Text("全部显示器","All displays");
            _receiverStatus.Visible=_pairedReceivers.Count>0;
            _receiverStatus.Text=UiLanguage.Text(
                $"{_pairedReceivers.Count} 台接收端 · {onlineReceivers} 台在线 · {availableDisplays} 块可用屏",
                $"{_pairedReceivers.Count} receivers · {onlineReceivers} online · {availableDisplays} available");
            if(!SystemInformation.HighContrast)
            {
                _receiverStatus.ForeColor=onlineReceivers>0?ScreenBridgeTheme.LiveInk:ScreenBridgeTheme.Muted;
                _receiverStatus.FillColor=onlineReceivers>0?ScreenBridgeTheme.LiveFill:ScreenBridgeTheme.NeutralFill;
            }
            _receiverSummary.Text=_pairedReceivers.Count==0
                ? UiLanguage.Text("从左侧添加接收端。","Add a receiver from the sidebar.")
                : UiLanguage.Text("所有已配对接收端的显示器集中平铺展示，可直接跨设备多选后一键并发连接。","Displays from all paired receivers are listed together for one-click cross-receiver connection.");
            _showAllDisplaysButton.Visible=false;
            _refreshAction.Visible=_pairedReceivers.Count>0;
            _refreshAction.Text=UiLanguage.Text("刷新全部","Refresh all");
            _headerAddReceiverButton.Visible=_pairedReceivers.Count>0;
            _removeReceiverAction.Visible=false;
        }
        else
        {
            var focusAddr=_receiverFilter!;
            _splitDisplayAction.Visible=true;
            _splitDisplayAction.Enabled=!_userBusy&&_connectCancellation is null&&CanPlanSplit(focusAddr);
            var focusStatus=_inventories.GetValueOrDefault(focusAddr);
            var repairReason=_repairReasons.GetValueOrDefault(focusAddr);
            var needsRepair=repairReason is not null;
            var offline=!needsRepair&&_offlineReceivers.Contains(focusAddr);
            var receiverInUse=!offline&&!needsRepair&&focusStatus?.Usage=="busy";
            var blocked=!offline&&!needsRepair&&focusStatus?.PlaybackSupported==false;
            var count=focusStatus?.Displays?.Count(output=>output.Modes is {Length:>0})??0;
            _receiverTitle.Text=focusAddr;
            _receiverStatus.Visible=focusStatus is not null||offline||needsRepair;
            _receiverStatus.Text=needsRepair?UiLanguage.Text("需重新配对","Re-pair needed"):
                offline?UiLanguage.Text("离线","Offline"):
                receiverInUse?UiLanguage.Text("使用中","In use"):
                $"{PlatformTagFor(focusAddr)} · {UiLanguage.Text("在线","Online")}";
            if(!SystemInformation.HighContrast)
            {
                _receiverStatus.ForeColor=needsRepair?ScreenBridgeTheme.Warning:offline?ScreenBridgeTheme.Muted:ScreenBridgeTheme.LiveInk;
                _receiverStatus.FillColor=needsRepair?ScreenBridgeTheme.DangerSurface:offline?ScreenBridgeTheme.NeutralFill:ScreenBridgeTheme.LiveFill;
            }
            _receiverSummary.Text=repairReason=="IDENTITY_CHANGED"?UiLanguage.Text("检测到此 IP 的接收端已重装或身份已变化，请重新输入 6 位配对码。","The receiver at this IP appears reinstalled or its identity changed. Enter its new 6-digit pairing code."):
                needsRepair?UiLanguage.Text("接收端已清除本机配对授权，请重新输入 6 位配对码。","This computer's pairing was revoked on the receiver. Enter its new 6-digit pairing code."):
                offline?UiLanguage.Text("显示上次读取的屏幕信息","Showing last known displays"):
                receiverInUse?UiLanguage.Text("另一台电脑正在使用此接收端。","Another computer is using this receiver."):
                blocked?PlaybackExplanation(focusStatus):
                focusStatus is null?UiLanguage.Text("正在读取显示器…","Reading displays…"):
                UiLanguage.Text($"已接入 {count} 块显示器",$"Displays attached: {count}");
            _showAllDisplaysButton.Visible=true;
            _refreshAction.Visible=true;
            _refreshAction.Text=UiLanguage.Text("刷新","Refresh");
            _headerAddReceiverButton.Visible=false;
            _removeReceiverAction.Visible=true;
            _removeReceiverAction.Enabled=!_userBusy&&_connectCancellation is null;
        }

        _emptyDisplays.Text=_pairedReceivers.Count==0
            ? UiLanguage.Text("配对后可以勾选要扩展的显示器。","Pair a receiver to select displays.")
            : UiLanguage.Text("当前筛选条件下没有可显示的屏幕。","No displays match the current filter.");
        _emptyDisplays.Visible=!_outputList.Visible;
        UpdateReceiverPicker();
        UpdateDisplayDetails();

        var run=_connectCancellation;
        var legacySingle=IsSingleLegacyOrMirrorMode();
        var anyDraft=_drafts.Count>0;
        var anyActive=AnyReceiverActive();
        var anyWaiting=AnyReceiverAutoWaiting();
        var anyError=AnyReceiverHasErrors();

        // Aggregate checked displays across ALL paired receivers.
        var totalChecked=0;
        var onlineChecked=0;
        var offlineChecked=0;
        var onlineTargetReceivers=0;
        var summaryLines=new List<string>();
        var anyResumePendingManual=false;

        foreach(var addr in _pairedReceivers.Keys.Order(StringComparer.Ordinal))
        {
            var c=_pairedReceivers[addr];
            var pref=SafeReadPreferences(c,prefCache);
            var sel=_drafts.GetValueOrDefault(c.Fingerprint)??pref.Selected??[];
            if(sel.Length==0)continue;
            if(pref.ResumeAtSignIn&&!pref.ResumeRequested)anyResumePendingManual=true;
            var status=_inventories.GetValueOrDefault(addr);
            var info=_receiverInfo.GetValueOrDefault(addr);
            var ctrl=_outputControllers[addr];
            var isRepair=_repairReasons.ContainsKey(addr);
            var isOffline=isRepair||_offlineReceivers.Contains(addr)||status is null;
            var isBlocked=!isOffline&&(status!.Usage=="busy"||status.PlaybackSupported==false||info?.OutputStreaming==false);

            if(isOffline||isBlocked)
            {
                totalChecked+=sel.Length;
                offlineChecked+=sel.Length;
                var names=string.Join(", ",sel.Select(s=>s.Connector));
                var note=isRepair?UiLanguage.Text("需重配对","re-pair"):isOffline?UiLanguage.Text("离线跳过","offline"):UiLanguage.Text("不可连","unavailable");
                summaryLines.Add($"{addr} · {names} ({note})");
            }
            else
            {
                var eligible=(pref with {Selected=sel}).Eligible(status!);
                totalChecked+=Math.Max(sel.Length,eligible.Length);
                onlineChecked+=eligible.Length;
                if(eligible.Length>0)onlineTargetReceivers++;
                var names=string.Join(", ",eligible.Length>0?eligible.Select(d=>d.Connector):sel.Select(s=>s.Connector));
                var tag=ctrl.Requested&&ctrl.HasSelection(sel)&&(pref with {Selected=sel}).MatchesAppliedSplit(status!)
                    ? DescribePlanPlayback(eligible,status!.Outputs,ctrl.Errors.Count!=0)
                    : UiLanguage.Text("待应用","pending");
                summaryLines.Add($"{addr} · {names} ({tag})");
            }
        }

        var needsApply=!legacySingle&&(anyDraft||AnyReceiverNeedsSelectionApply(prefCache));
        var focusNeedsRepair=_receiverFilter is { } fa&&_repairReasons.ContainsKey(fa);
        _primaryDisconnect=!focusNeedsRepair&&!legacySingle&&anyActive&&!needsApply&&!anyError;
        if(legacySingle)
            _primaryDisconnect=!focusNeedsRepair&&(_desiredConnection&&_desiredLayout==SelectedLayout);

        _planState.Text=legacySingle?"":
            anyDraft?UiLanguage.Text("有未保存更改","Unsaved changes"):
            totalChecked>0?UiLanguage.Text("已保存","Saved"):UiLanguage.Text("未选择","None selected");
        if(!SystemInformation.HighContrast)_planState.ForeColor=anyDraft?ScreenBridgeTheme.Warning:ScreenBridgeTheme.Muted;

        _planSummary.Text=legacySingle?"":
            UiLanguage.Text($"已选 {totalChecked} 块显示器 · {onlineChecked} 块在线可连",$"Selected {totalChecked} · {onlineChecked} online");
        _planScreens.Text=string.Join("\n",summaryLines);
        _planScreens.Visible=!legacySingle&&summaryLines.Count>0;

        _planHint.Text=legacySingle?"":
            onlineTargetReceivers>0?UiLanguage.Text($"涉及 {onlineTargetReceivers} 台在线接收端 · 将统一分配 {onlineChecked} 块虚拟屏",$"{onlineTargetReceivers} online receiver(s) · {onlineChecked} virtual display(s)"):
            offlineChecked>0?UiLanguage.Text("当前所选接收端离线，上线后自动保留。","Selected receivers are offline; saved selections are kept."):
            anyResumePendingManual?UiLanguage.Text("手动连接一次后启用登录自动连接。","Connect once to enable sign-in reconnection."):"";
        _planHint.Visible=_planHint.Text.Length>0;
        _planSummary.Visible=_planState.Visible=!legacySingle;
        _savePlan.Visible=!legacySingle&&anyDraft&&run is null;
        _savePlan.Enabled=!_userBusy;

        var activeDisplayCount=_outputControllers.Values.Sum(c=>c.ActiveOutputs().Count)+(_desiredConnection?1:0);
        _disconnectAction.Text=activeDisplayCount>0
            ? UiLanguage.Text($"全部断开 ({activeDisplayCount} 块活动中)",$"Disconnect all ({activeDisplayCount} active)")
            : UiLanguage.Text("全部断开","Disconnect all");
        _disconnectAction.Visible=anyWaiting||(anyActive&&(needsApply||anyError||run is not null));
        _disconnectAction.Enabled=!_userBusy;

        var errorCount=_unifiedConnectErrors.Count+_outputControllers.Values.Sum(c=>c.Requested?c.Errors.Count:0);
        _primaryAction.Text=run is not null?(run.IsCancellationRequested?UiLanguage.Text("正在取消…","Cancelling…"):UiLanguage.Text("取消连接","Cancel connection")):
            focusNeedsRepair?UiLanguage.Text("重新配对","Re-pair"):
            legacySingle?(_primaryDisconnect?UiLanguage.Text("断开","Disconnect"):UiLanguage.Text("连接","Connect")):
            needsApply?(onlineChecked>0?UiLanguage.Text($"保存并应用 ({onlineChecked} 块在线)",$"Save and apply ({onlineChecked} online)"):UiLanguage.Text("保存并应用","Save and apply")):
            anyError&&anyActive?UiLanguage.Text($"重试失败显示器 ({errorCount})",$"Retry failed ({errorCount})"):
            _primaryDisconnect?UiLanguage.Text("全部断开","Disconnect all"):
            onlineChecked>0?UiLanguage.Text($"连接已选 ({onlineChecked} 块)",onlineChecked==1?"Connect 1 display":$"Connect {onlineChecked} displays"):
            UiLanguage.Text("连接","Connect");

        _primaryAction.Enabled=run is not null?!run.IsCancellationRequested:
            !_userBusy&&_pairedReceivers.Count>0&&(focusNeedsRepair||legacySingle||_primaryDisconnect||onlineChecked>0||(anyActive&&needsApply));
        _outputList.ReadOnly=run is not null;
        _signIn.Enabled=_followPower.Enabled=_pairedReceivers.Count>0&&!_userBusy;
        _jumpToLayoutButton.Enabled=!_userBusy;
        _selectAvailableButton.Enabled=!_userBusy&&run is null&&availableDisplays>0;
        _clearSelectionButton.Enabled=!_userBusy&&run is null&&totalChecked>0;
        UpdateLayoutActionStates();
    }

    async Task DashboardConnect()
    {
        if(_receiverFilter is { } focusAddr&&_repairReasons.ContainsKey(focusAddr))
        {
            await ShowAddReceiver(focusAddr);
            return;
        }
        if(_primaryDisconnect)
        {
            if(IsSingleLegacyOrMirrorMode())await Pause();
            else await DisconnectAllAsync();
            return;
        }
        await RunConnect(useDraft:true);
    }

    internal static string DescribePlanPlayback(DisplayInfo[] eligible, OutputStatus[]? outputs, bool hasError)
    {
        var selected = (outputs ?? []).Where(output => !output.Occupied && eligible.Any(display => display.Connector == output.Connector)).ToArray();
        if (hasError || selected.Any(output => !string.IsNullOrEmpty(output.LastError))) return Text("连接异常", "connection issue");
        if (eligible.Length > 0 && eligible.All(display => selected.Any(output => output.Connector == display.Connector && output.State == "streaming")))
            return Text("已连接", "connected");
        if (eligible.Length > 0 && eligible.All(display => selected.Any(output => output.Connector == display.Connector && output.State is "streaming" or "rendering_unverified")))
            return Text("已解码，待确认画面", "decoding; picture unverified");
        return selected.Any(output => output.State is "starting" or "video_pairing" or "placing")
            ? Text("正在连接", "connecting") : Text("等待接收端画面", "waiting for receiver picture");
    }

    async Task RunConnect(bool useDraft)
    {
        if(_connectCancellation is not null)return;
        using var run=new CancellationTokenSource();
        _connectCancellation=run;
        var previousStatus=(_statusMessage,_status.Text);
        try
        {
            UpdateDashboard();
            try { await ApplyUnifiedPlanAsync(run.Token,allowElevation:true,useDrafts:useDraft); }
            catch(ElevationConfirmationRequiredException ex)
            {
                if(MessageBox.Show(this,ex.Prompt.Message,ex.Prompt.Title,MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Information,MessageBoxDefaultButton.Button2)!=DialogResult.OK)
                {
                    (_statusMessage,_status.Text)=previousStatus;
                    return;
                }
                await ApplyUnifiedPlanAsync(run.Token,allowElevation:true,useDrafts:useDraft,confirmElevation:true);
            }
        }
        catch(OperationCanceledException) when(run.IsCancellationRequested)
        {
            SetStatus(()=>UiLanguage.Text("已取消本次连接。","Connection cancelled."));
        }
        finally
        {
            _connectCancellation=null;
            if(!IsDisposed)UpdateDashboard();
        }
    }

    void UpdateDisplayDetails()
    {
        var targetAddr=_expandedRowAddress??_receiverFilter??_client?.Address.ToString();
        var targetStatus=targetAddr is not null?_inventories.GetValueOrDefault(targetAddr):_box;
        var targetCtrl=targetAddr is not null&&_outputControllers.TryGetValue(targetAddr,out var c)?c:_multi;
        var current=_expandedDisplay?.Resolve(targetStatus?.Displays??[]);
        if(current is not null)_lastExpandedDisplay=current;
        var display=_expandedDisplay is null?null:current??_lastExpandedDisplay;
        var detailsVisible=display is not null&&targetAddr is not null&&_pairedReceivers.ContainsKey(targetAddr);
        _displayDetails.Visible=detailsVisible;
        if(!detailsVisible||display is null)return;
        var output=current is null?null:targetStatus?.Outputs?.FirstOrDefault(item=>item.Connector==display.Connector);
        var native=display.Native??display.Preferred;
        string Describe(Mode? mode)=>mode is {Width:>0,Height:>0}?$"{mode.Width} × {mode.Height} · {mode.Rate:0.##} Hz":UiLanguage.Text("未读取","Unavailable");
        var info=targetAddr is not null?_receiverInfo.GetValueOrDefault(targetAddr):null;
        var profile=output?.StreamProfile;
        var dpi=profile is not null?Profiles.RecommendDpi(display,profile):null;
        var streamDesc=profile is null
            ? UiLanguage.Text("未连接","Not streaming")
            : $"{profile.Width} × {profile.Height} · {profile.Fps} Hz · {profile.BitrateKbps / 1000.0:0.#} Mbps";
        var text=$"{targetAddr}  ·  {UiLanguage.Text("显示器","Display")} {display.Number} · {display.Connector}\n\n"+
            $"{UiLanguage.Text("EDID 原生分辨率","EDID native resolution")}    {Describe(native)}\n"+
            $"{UiLanguage.Text("实际输出","Current output")}    {Describe(display.Active?display.Current:null)}\n"+
            $"{UiLanguage.Text("Windows 虚拟屏","Windows virtual display")}    {Describe(targetCtrl.ReadWindowsMode(display.Connector))}\n"+
            $"{UiLanguage.Text("串流模式","Stream mode")}    {streamDesc}";
        var displayPower=output?.PowerState switch
        {
            "standby"=>Text("显示器待机","Display standby"),
            "blackout"=>Text("屏幕遮黑","Screen blacked out"),
            "locked"=>Text("Windows 已锁定","Windows is locked"),
            "waking"=>Text("正在恢复画面","Restoring display"),
            "wake_failed"=>Text("显示器唤醒失败","Display wake failed"),
            _=>null
        };
        if(displayPower is not null)text+=$"\n{Text("电源状态","Display power")}    {displayPower}";
        if(output is not null&&(!string.IsNullOrWhiteSpace(output.Codec)||!string.IsNullOrWhiteSpace(output.Decoder)||output.ConnectMs>0))
        {
            var decodeParts=new List<string>();
            if(!string.IsNullOrWhiteSpace(output.Codec))decodeParts.Add(output.Codec);
            if(!string.IsNullOrWhiteSpace(output.Decoder))decodeParts.Add(output.Decoder);
            if(output.ConnectMs>0)decodeParts.Add(UiLanguage.Text($"就绪 {output.ConnectMs} ms",$"ready {output.ConnectMs} ms"));
            text+=$"\n{UiLanguage.Text("实际编解码","Active decode")}    {string.Join(" · ",decodeParts)}";
        }
        if(info?.Hardware is { } hw)
        {
            var hwParts=new List<string>();
            if(!hw.HardwareDecode) hwParts.Add(UiLanguage.Text("软件解码回退","Software decode fallback"));
            else if(!string.IsNullOrWhiteSpace(hw.VaapiDriver)) hwParts.Add($"VA-API {hw.VaapiDriver}");
            else if(!string.IsNullOrWhiteSpace(hw.Vendor)) hwParts.Add(hw.Vendor);
            if(hw.Codecs is { Length: > 0 }) hwParts.Add(string.Join("/", hw.Codecs));
            if(hw.MaxBitrateKbps>0) hwParts.Add($"≤ {hw.MaxBitrateKbps / 1000} Mbps");
            if(!string.IsNullOrWhiteSpace(hw.Model)) hwParts.Add(hw.Model);
            if(hwParts.Count>0)
                text+=$"\n{UiLanguage.Text("接收端硬件","Receiver hardware")}    {string.Join(" · ",hwParts)}";
        }
        if(info?.TouchReturn==true)
        {
            var touchMode=info.TouchStream
                ? UiLanguage.Text("持久 TLS 流式触控","Persistent TLS touch stream")
                : UiLanguage.Text("长轮询触控","Long-poll touch");
            text+=$"\n{UiLanguage.Text("触控回传","Touch return")}    {touchMode}";
        }
        if(targetStatus?.PlaybackSupported==false)
            text+="\n\n"+PlaybackExplanation(targetStatus);
        if(display.Active&&native is not null&&(display.Current.Width!=native.Width||display.Current.Height!=native.Height))
            text+="\n\n"+UiLanguage.Text("接收端正在使用兼容输出尺寸。扩展连接跟随实际输出。","The receiver is using a compatibility mode. Extended streaming follows its current output size.");
        if(dpi is not null)text+="\n\n"+UiLanguage.Text($"推荐 Windows 缩放 {dpi}%。",$"Recommended Windows scaling: {dpi}%.");
        _displayDetails.Text=current is not null?text:text+"\n\n"+UiLanguage.Text("显示器暂未接入，以上为上次读取的信息。","The display is unavailable. Last known details are shown.");
    }

    void ToggleDisplayDetails(OutputSelection selection)
    {
        _expandedDisplay=_expandedDisplay==selection?null:selection;
        _lastExpandedDisplay=null;
        UpdateDisplayDetails();
    }

    Task ShowAddReceiver()=>ShowAddReceiver(null);

    Task ShowAddReceiver(string? initialAddress)
    {
        using var dialog=new AddReceiverDialog(initialAddress,_baseFont??Font,BrandIcon,PairReceiver,
            candidate=>FindSavedReceiver(candidate) is not null);
        if(dialog.ShowDialog(this)!=DialogResult.OK||dialog.RegisteredAddress is not { } address)return Task.CompletedTask;
        return OpenReceiver(address,toggleFilter:false);
    }

    string? KnownReceiverId(string address)=>_inventories.GetValueOrDefault(address)?.DeviceId
        ??_receiverInfo.GetValueOrDefault(address)?.DeviceId??_receiverDeviceIds.GetValueOrDefault(address);

    BoxClient? FindSavedReceiver(ReceiverDiscovery.Candidate candidate)=>_pairedReceivers.Values
        .Where(client=>candidate.MatchesSavedIdentity(client.Fingerprint,KnownReceiverId(client.Address.ToString())))
        .OrderByDescending(client=>client.Address.Equals(candidate.Address)).FirstOrDefault();

    async Task<string> OpenDiscoveredReceiver(ReceiverDiscovery.Candidate candidate,CancellationToken cancellation)
    {
        var old=FindSavedReceiver(candidate)??throw new BoxRequestException("AUTH_EXPIRED");
        var original=old.Address.ToString();
        var address=candidate.Address.ToString();
        using var moved=old.AtAddress(candidate.Address);
        await VerifyDiscoveredReceiver(moved,candidate,cancellation);
        if(original==address)return address;
        var newFolder=PairedFolder(address);
        var newRecord=Path.Combine(newFolder,"device.json");
        if(_pairedReceivers.ContainsKey(address)||File.Exists(newRecord))
            throw new InvalidOperationException(Text("此 IP 已有其他接收端记录。请使用手动配对。","This IP has another saved receiver. Pair it manually."));
        if(ReceiverSessionActive(old))
            throw new InvalidOperationException(Text("原连接仍在使用。请先断开再切换地址。","The previous connection is still active. Disconnect before switching addresses."));
        cancellation.ThrowIfCancellationRequested();
        bool replaceLegacy=LegacyAddress()==original;
        _preferences.AdoptLegacy(old);
        SavePairing(newFolder,address,old.Fingerprint,old.PairingToken,candidate.DeviceId);
        var obsolete=Path.Combine(PairedFolder(original),"device.json");
        try { File.Delete(obsolete); }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(newRecord); }
            catch(Exception rollback) when(rollback is IOException or UnauthorizedAccessException) { }
            throw;
        }
        if(replaceLegacy)
        {
            try { SavePairing(_settingsFolder,address,old.Fingerprint,old.PairingToken,candidate.DeviceId); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
        }
        var registered=old.AtAddress(candidate.Address);
        ForgetReceiverAddress(original);
        RegisterReceiver(registered);
        _receiverDeviceIds[address]=candidate.DeviceId;
        return address;
    }

    static async Task VerifyDiscoveredReceiver(BoxClient client,ReceiverDiscovery.Candidate candidate,CancellationToken cancellation)
    {
        using var probe=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        probe.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var status=await client.Status(probe.Token);
            if(!StringComparer.OrdinalIgnoreCase.Equals(status.DeviceId,candidate.DeviceId))throw new BoxRequestException("PAIR_TARGET_CHANGED");
            if(!status.Paired)throw new BoxRequestException("AUTH_EXPIRED");
        }
        catch(HttpRequestException error) when(BoxClient.IsIdentityMismatch(error))
        {
            throw new BoxRequestException("PAIR_TARGET_CHANGED");
        }
    }

    bool ReceiverSessionActive(BoxClient client)=>client.HasLease||_outputControllers.GetValueOrDefault(client.Address.ToString())?.Requested==true||
        _resumePending.Contains(client.Address.ToString())||client==_client&&_desiredConnection;

    async Task<string> PairReceiver(IPAddress address,string pin,ReceiverDiscovery.Candidate? expected,CancellationToken cancellation)
    {
        var key=address.ToString();
        string? replacedFingerprint=null;
        string? replacedDeviceId=null;
        ReceiverPreferences? replacedPrefs=null;
        if(_pairedReceivers.TryGetValue(key,out var existing))
        {
            replacedFingerprint=existing.Fingerprint;
            replacedDeviceId=KnownReceiverId(key);
            try { replacedPrefs=_preferences.Read(existing); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { }
            using var probe=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            probe.CancelAfter(TimeSpan.FromSeconds(3));
            if(expected is null||StringComparer.OrdinalIgnoreCase.Equals(existing.Fingerprint,expected.Fingerprint))
            {
                try
                {
                    if(expected is null)await ReadInventory(existing,probe.Token);
                    else await VerifyDiscoveredReceiver(existing,expected,probe.Token);
                    return key;
                }
                catch(BoxRequestException error) when(error.Code=="PAIR_TARGET_CHANGED") { throw; }
                catch(Exception error) when((error is HttpRequestException or BoxRequestException or OperationCanceledException)&&!cancellation.IsCancellationRequested) { }
            }
            if(!_repairReasons.ContainsKey(key)&&ReceiverSessionActive(existing))
                throw new InvalidOperationException(UiLanguage.Text("此地址原有扩展会话仍在工作，请先断开。","A previous session is still extending at this address. Disconnect it first."));
        }
        var result=await ShortPairing.Pair(_settingsFolder,address,pin,cancellation,expected);
        using var initial=new BoxClient(key,result.Fingerprint!,result.Token!);
        var keepNewToken=false;
        try
        {
            var related=_pairedReceivers.Values.Where(client=>client.Fingerprint==initial.Fingerprint).ToArray();
            var old=related.FirstOrDefault(client=>client.Address.Equals(address))??related.FirstOrDefault();
            var oldAddress=old?.Address.ToString();
            var reconnect=oldAddress is not null&&oldAddress!=key&&
                (_outputControllers[oldAddress].Requested||_resumePending.Contains(oldAddress));
            var restoreMigrated=oldAddress is not null&&_launchHidden&&_unverifiedPlans.Contains(oldAddress);
            var preferences=_preferences.Read(initial);
            var token=result.Token!;
            if(old is not null)
            {
                // Adopt legacy address files only after the old pairing has authenticated.
                using var moved=old.AtAddress(address);
                using var probe=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                probe.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var status=await moved.Status(probe.Token);
                    if(!status.Paired||!StringComparer.Ordinal.Equals(status.DeviceId,result.DeviceId))throw new BoxRequestException("AUTH_EXPIRED");
                    if(_preferences.AdoptLegacy(old))preferences=_preferences.Read(initial);
                    token=old.PairingToken;
                }
                catch(BoxRequestException error) when(error.Code=="AUTH_EXPIRED")
                {
                    _preferences.ArchiveUnverifiedLegacy(old);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            if(oldAddress!=key)_preferences.ArchiveUnverifiedLegacy(initial);
            SavePairing(PairedFolder(key),key,initial.Fingerprint,token,result.DeviceId);
            keepNewToken=token==result.Token;
            var legacy=LegacyAddress();
            if(_pairedReceivers.Count==0||legacy==key||related.Any(client=>client.Address.ToString()==legacy))
                SavePairing(_settingsFolder,key,initial.Fingerprint,token,result.DeviceId);
            if(existing is not null)
            {
                if(existing==_client&&_desiredConnection)
                {
                    ClearLegacyConnection();
                    if(_desiredVideoPort!=0)_capture.Stop();
                    ReleaseLegacyDisplay();
                }
                ForgetReceiverAddress(key);
            }
            var registeredClient=new BoxClient(key,initial.Fingerprint,token);
            RegisterReceiver(registeredClient);
            if(result.DeviceId is {Length:32})_receiverDeviceIds[key]=result.DeviceId;
            _repairReasons.Remove(key);
            _offlineReceivers.Remove(key);
            if(replacedFingerprint is not null&&!StringComparer.OrdinalIgnoreCase.Equals(replacedFingerprint,initial.Fingerprint))
            {
                // Receiver at this IP was reinstalled with a new identity: clean up stale local artifacts and
                // inherit safe general preferences only for genuinely new identities (never overwriting an already-paired
                // receiver that moved to this IP, and never carrying over ResumeRequested or stale display selections).
                _drafts.Remove(replacedFingerprint);
                if(related.Length==0&&replacedPrefs is not null&&_preferences.Read(registeredClient).Selected is null)
                    _preferences.Save(registeredClient,new ReceiverPreferences(
                        Selected:null,
                        ResumeAtSignIn:replacedPrefs.ResumeAtSignIn,
                        ResumeRequested:false,
                        FollowWindows:replacedPrefs.FollowWindows,
                        Experimental:replacedPrefs.Experimental));
                if(replacedDeviceId is {Length:32}&&!StringComparer.OrdinalIgnoreCase.Equals(replacedDeviceId,result.DeviceId))
                {
                    _reservations.TrackPreviousBindings(MultiDisplay.ReadSavedBindings(_settingsFolder,replacedDeviceId));
                    _reservations.Release(replacedDeviceId);
                    _reservations.Trim();
                    try
                    {
                        using var revokeTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await CaptureService.TryRevokeDeviceAsync(replacedDeviceId,revokeTimeout.Token);
                    }
                    catch(OperationCanceledException) { }
                }
                CleanupReplacedIdentity(_settingsFolder,replacedFingerprint,replacedDeviceId,initial.Fingerprint,result.DeviceId,_layoutStore);
                SyncStartup();
            }
            foreach(var oldClient in related.Where(client=>!client.Address.Equals(address)))
            {
                var obsolete=oldClient.Address.ToString();
                ForgetReceiverAddress(obsolete);
                var obsoletePath=Path.Combine(PairedFolder(obsolete),"device.json");
                if(File.Exists(obsoletePath))File.Delete(obsoletePath);
            }
            if(reconnect&&preferences.ResumeRequested||restoreMigrated&&preferences.Resume)_resumePending.Add(key);
            return key;
        }
        finally
        {
            if(!keepNewToken)
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await initial.Unpair(cleanup.Token); }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException or JsonException) { }
            }
        }
    }

    void ForgetReceiverAddress(string address)
    {
        _inventories.Remove(address);
        _receiverInfo.Remove(address);
        _receiverDeviceIds.Remove(address);
        _repairReasons.Remove(address);
        _offlineReceivers.Remove(address);
        _resumePending.Remove(address);
        _unverifiedPlans.Remove(address);
        _resumeRetry.Remove(address);
        _powerDelivery.Forget(address);
        _unifiedConnectErrors.Remove(address);
        _lastReceiverProbe.Remove(address);
        _pendingRotationResumes.Remove(address);
        _releasedRegions.Remove(address);
        _temporaryRegions.Remove(address);
        if(_receiverFilter==address)_receiverFilter=null;
        if(_expandedRowAddress==address){_expandedRowAddress=null;_expandedDisplay=null;}
        if(_outputControllers.Remove(address,out var controller))controller.Dispose();
        if(_pairedReceivers.Remove(address,out var client))
        {
            _pendingRotations.Remove(client);
            if(_client==client)_client=null;
            client.Dispose();
        }
    }
}
