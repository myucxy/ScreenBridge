using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    readonly FlowLayoutPanel _receiverNavigation = new() { Dock=DockStyle.Fill, FlowDirection=FlowDirection.TopDown, WrapContents=false, AutoScroll=true };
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
    readonly RoundedButton _firstReceiverAction = new() { Name="AddFirstReceiver", AutoSize=true };
    readonly ToolTip _dashboardTips=new();
    readonly Dictionary<string,RoundedButton> _receiverButtons = new(StringComparer.Ordinal);
    readonly Dictionary<string,OutputSelection[]> _drafts = new(StringComparer.Ordinal);
    readonly Dictionary<string,BoxStatus> _inventories = new(StringComparer.Ordinal);
    readonly Dictionary<string,BoxInfo> _receiverInfo = new(StringComparer.Ordinal);
    readonly HashSet<string> _offlineReceivers = new(StringComparer.Ordinal);
    CancellationTokenSource? _connectCancellation;
    bool _userBusy;
    bool _primaryDisconnect;
    FlowLayoutPanel _advanced = null!;
    Form _settingsWindow = null!;
    Label _settingsStatus = null!;
    Label _settingsReceiver = null!;
    readonly List<Control> _receiverSettings=[];
    Control _receiverEmptyState = null!;
    Control _displayWorkspace = null!;

    void BuildDashboard()
    {
        AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=new Size(1120,640);
        MinimumSize=new Size(760,500);
        StartPosition=FormStartPosition.CenterScreen;
        _baseFont=new Font("Segoe UI",10);
        _titleFont=new Font("Segoe UI",23,FontStyle.Bold);
        Font=_baseFont;

        var frame=new TableLayoutPanel { Dock=DockStyle.Fill, RowCount=1, ColumnCount=2, Margin=Padding.Empty };
        frame.ColumnStyles.Add(new(SizeType.Absolute,210));
        frame.ColumnStyles.Add(new(SizeType.Percent,100));
        frame.RowStyles.Add(new(SizeType.Percent,100));
        frame.GrowStyle=TableLayoutPanelGrowStyle.FixedSize;
        Controls.Add(frame);

        var side=new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(14,21,14,14), RowCount=4, ColumnCount=1, Margin=Padding.Empty };
        side.RowStyles.Add(new(SizeType.Absolute,63));
        side.RowStyles.Add(new(SizeType.Absolute,40));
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
        var receiverNavHeader=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=1, Margin=new Padding(0,0,0,7) };
        receiverNavHeader.ColumnStyles.Add(new(SizeType.Percent,100));
        receiverNavHeader.ColumnStyles.Add(new(SizeType.Absolute,34));
        receiverNavHeader.RowStyles.Add(new(SizeType.Percent,100));
        var receiverNavTitle=SectionTitle("接收端","Receivers");
        receiverNavTitle.Anchor=AnchorStyles.Left;
        receiverNavTitle.Margin=new Padding(0);
        receiverNavHeader.Controls.Add(receiverNavTitle,0,0);
        var add=(RoundedButton)ActionButton("+","+",ShowAddReceiver);
        add.Name="AddReceiver";
        add.AutoSize=false;
        add.Dock=DockStyle.Fill;
        add.Margin=Padding.Empty;
        receiverNavHeader.Controls.Add(add,1,0);
        side.Controls.Add(receiverNavHeader,0,1);
        side.Controls.Add(_receiverNavigation,0,2);
        var settings=new RoundedButton { Name="OpenSettings", Dock=DockStyle.Fill, Margin=new Padding(0,6,0,0), TextAlign=ContentAlignment.MiddleLeft };
        Bind(settings,"设置","Settings");
        settings.Click+=(_,_)=>OpenSettings();
        _actionButtons.Add(settings);
        side.Controls.Add(settings,0,3);
        _translate.Add(()=>{
            var label=UiLanguage.Text("添加接收端","Add receiver");
            add.AccessibleName=label;
            _dashboardTips.SetToolTip(add,label);
        });

        var scroll=new Panel { Dock=DockStyle.Fill, AutoScroll=true, Margin=Padding.Empty };
        frame.Controls.Add(scroll,1,0);
        var content=new TableLayoutPanel { Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(22,21,22,16), Margin=Padding.Empty };
        content.ColumnStyles.Add(new(SizeType.Percent,100));
        scroll.Controls.Add(content);
        var header=new RoundedCard { Dock=DockStyle.Top, AutoSize=true, ColumnCount=2, Padding=new Padding(23,17,18,15), Margin=new Padding(0,0,0,16), MinimumSize=new Size(0,112), CornerRadius=15,
            SurfaceColor=ScreenBridgeTheme.HeaderDeep, HighlightColor=ScreenBridgeTheme.HeaderGlow, OutlineColor=ScreenBridgeTheme.HeaderBorder };
        header.ColumnStyles.Add(new(SizeType.Percent,100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        header.Controls.Add(_receiverTitle,0,0);
        _receiverTitle.Font=_titleFont;
        var receiverMeta=Stack(FlowDirection.LeftToRight);
        _receiverSummary.Margin=new Padding(0,3,0,0);
        receiverMeta.Controls.AddRange([_receiverStatus,_receiverSummary]);
        header.Controls.Add(receiverMeta,0,1);
        WireAction(_refreshAction,"刷新","Refresh",RefreshBox);
        _refreshAction.AutoSize=true;
        header.Controls.Add(_refreshAction,1,0);
        header.SetRowSpan(_refreshAction,2);
        _refreshAction.Anchor=AnchorStyles.Right;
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
        columns.ColumnStyles.Add(new(SizeType.Absolute,265));
        content.Controls.Add(columns);
        _translate.Add(()=>emptyHint.MaximumSize=new Size(Math.Max(ScaleWidth(180),emptyState.ClientSize.Width-emptyState.Padding.Horizontal),0));
        emptyState.SizeChanged+=(_,_)=>emptyHint.MaximumSize=new Size(Math.Max(ScaleWidth(180),emptyState.ClientSize.Width-emptyState.Padding.Horizontal),0);
        _displayWorkspace=columns;
        _receiverEmptyState=emptyState;
        var displays=new RoundedCard { AutoSize=true, Dock=DockStyle.Top, ColumnCount=1, Padding=new Padding(14,13,14,13), Margin=new Padding(0,0,15,0) };
        displays.ColumnStyles.Add(new(SizeType.Percent,100));
        columns.Controls.Add(displays,0,0);
        displays.Controls.Add(SectionTitle("显示器","Displays"));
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
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=19, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=33, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewTextBoxColumn { FillWeight=34, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true });
        _outputList.Columns.Add(new DataGridViewButtonColumn { FillWeight=16, MinimumWidth=55, SortMode=DataGridViewColumnSortMode.NotSortable, ReadOnly=true, FlatStyle=FlatStyle.Flat, UseColumnTextForButtonValue=true });
        _translate.Add(()=>{
            string[] titles=["",UiLanguage.Text("显示器","Display"),UiLanguage.Text("实际输出","Current output"),UiLanguage.Text("状态","Status"),""];
            for(var i=0;i<titles.Length;i++)_outputList.Columns[i].HeaderText=titles[i];
            ((DataGridViewButtonColumn)_outputList.Columns[4]).Text=UiLanguage.Text("详情","Details");
        });
        _outputList.CurrentCellDirtyStateChanged+=(_,_)=>{ if(_outputList.IsCurrentCellDirty)_outputList.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _outputList.CellValueChanged+=(_,args)=>{
            if(_renderingOutputs||args.RowIndex<0||args.ColumnIndex!=0||_client is null)return;
            var key=_client.Fingerprint;
            ReceiverPreferences saved;
            try { saved=_preferences.Read(_client); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException)
            {
                _actionStatus.Text=UiLanguage.Text("无法读取默认方案。原配置已保留。","Could not read the default plan. The original file is retained.");
                return;
            }
            var draft=ReadCheckedDisplays(_drafts.TryGetValue(key,out var previous)?saved with {Selected=previous}:saved);
            if(saved.Selected is not null&&draft.ToHashSet().SetEquals(saved.Selected))_drafts.Remove(key);
            else _drafts[key]=draft;
            UpdateOutputList();
        };
        _outputList.CellContentClick+=(_,args)=>{
            if(args.RowIndex>=0&&args.ColumnIndex==4&&_outputList.Rows[args.RowIndex].Tag is OutputSelection choice)
                ToggleDisplayDetails(choice);
        };
        _outputList.DetailsRequested+=ToggleDisplayDetails;
        displays.Controls.Add(_displayDetails);
        displays.SizeChanged+=(_,_)=>_displayDetails.MaximumSize=new Size(Math.Max(1,displays.ClientSize.Width-displays.Padding.Horizontal-6),0);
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
        planHeader.Controls.Add(SectionTitle("默认方案","Default plan"),0,0);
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
        Bind(_signIn,"登录 Windows 后自动连接","Connect at Windows sign-in");
        Bind(_followPower,"跟随 Windows 熄屏和唤醒","Follow Windows display power");
        _signIn.CheckedChanged+=(_,_)=>{if(!_renderingOutputs){ChangePreferences(p=>p with {ResumeAtSignIn=_signIn.Checked},updateStartup:true);UpdateDashboard();}};
        _followPower.CheckedChanged+=(_,_)=>{if(!_renderingOutputs)ChangePreferences(p=>p with {FollowWindows=_followPower.Checked});};
        var planActions=new Control[]{_signIn,_followPower,_primaryAction,_savePlan,_disconnectAction};
        for(var index=0;index<planActions.Length;index++)
        {
            var control=planActions[index];
            control.Dock=DockStyle.Top;
            control.Margin=new Padding(0,6,0,0);
            plan.Controls.Add(control,0,index+4);
        }
        void SizePlanActions()
        {
            foreach(var control in planActions)control.MinimumSize=new Size(0,ScaleWidth(control is Button?38:37));
        }
        DpiChanged+=(_,_)=>SizePlanActions();
        SizePlanActions();
        plan.SizeChanged+=(_,_)=>{
            var width=Math.Max(1,plan.ClientSize.Width-plan.Padding.Horizontal);
            foreach(var label in planLabels)label.MaximumSize=new Size(width,0);
        };
        _primaryAction.Click+=async (_,_)=>{
            if(_connectCancellation is { } run){run.Cancel();UpdateDashboard();return;}
            await Act(DashboardConnect,userAction:true);
        };
        WireAction(_savePlan,"保存为默认","Save as default",()=>{SaveDraft();return Task.CompletedTask;});
        WireAction(_disconnectAction,"断开","Disconnect",Pause);

        _status.AutoSize=true;
        _status.MaximumSize=new Size(680,0);
        content.Controls.Add(_actionStatus);
        content.Controls.Add(_status);
        BuildSettings();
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
            displays.Margin=narrow?new Padding(0,0,0,13):new Padding(0,0,15,0);
            columns.ResumeLayout();
        }
        scroll.SizeChanged+=(_,_)=>ResponsiveLayout();
        ResponsiveLayout();
        ScreenBridgeTheme.Apply(this,_primaryAction);
        if(SystemInformation.HighContrast)return;
        add.Padding=Padding.Empty;
        _firstReceiverAction.Primary=true;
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
        _outputList.RowTemplate.Height=ScaleWidth(52);
        _outputList.Columns[2].DefaultCellStyle.WrapMode=DataGridViewTriState.True;
        _receiverNavigation.BackColor=side.BackColor;
        foreach(var control in new Control[]{_signIn,_followPower,_planState,_planSummary,_planHint,_receiverTitle,_receiverSummary,receiverMeta,planHeader,planHeader.GetControlFromPosition(0,0)!})
            control.BackColor=Color.Transparent;
        _planScreens.ForeColor=ScreenBridgeTheme.TagInk;
        brandText.Controls[0].BackColor=brandText.Controls[1].BackColor=side.BackColor;
        displays.GetControlFromPosition(0,0)!.BackColor=Color.Transparent;
        _emptyDisplays.BackColor=Color.Transparent;
        _displayDetails.ForeColor=ScreenBridgeTheme.Muted;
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
        _settingsWindow=new Form { Name="SettingsWindow", Icon=BrandIcon, Font=Font, AutoScaleMode=AutoScaleMode.Dpi,
            StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(565,442), MinimumSize=new Size(445,340),
            ShowInTaskbar=false, MinimizeBox=false, MaximizeBox=false };
        _settingsWindow.HandleCreated+=(_,_)=>WindowChrome.Apply(_settingsWindow);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(17), ColumnCount=1, RowCount=3 };
        layout.ColumnStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        _settingsWindow.Controls.Add(layout);

        var menu=Stack(FlowDirection.LeftToRight);
        var generalTab=new RoundedButton { Name="GeneralSettingsTab", AutoSize=true };
        var deviceTab=new RoundedButton { Name="DeviceSettingsTab", AutoSize=true };
        Bind(generalTab,"常规","General");
        Bind(deviceTab,"设备与诊断","Device and diagnostics");
        menu.Controls.AddRange([generalTab,deviceTab]);
        menu.Margin=new Padding(0,0,0,10);
        layout.Controls.Add(menu,0,0);

        var pages=new Panel { Dock=DockStyle.Fill, Margin=Padding.Empty, AutoScroll=true };
        layout.Controls.Add(pages,0,1);
        var general=new RoundedCard { Name="GeneralSettingsPage", Dock=DockStyle.Top, AutoSize=true, ColumnCount=1, Padding=new Padding(15), Margin=Padding.Empty };
        general.Controls.Add(SectionTitle("界面语言","Interface language"));
        var languages=Stack(FlowDirection.LeftToRight);
        languages.Margin=new Padding(0,4,0,0);
        var chinese=new RoundedButton { Name="LanguageChinese", Text="简体中文", AutoSize=true };
        var english=new RoundedButton { Name="LanguageEnglish", Text="English", AutoSize=true };
        languages.Controls.AddRange([chinese,english]);
        chinese.Click+=(_,_)=>ChangeLanguage("zh-CN");
        english.Click+=(_,_)=>ChangeLanguage("en");
        _translate.Add(()=>{
            UpdateSettingsChoice(chinese,Current=="zh-CN");
            UpdateSettingsChoice(english,Current=="en");
        });
        general.Controls.Add(languages);

        _advanced=Stack();
        _advanced.Name="DeviceSettingsPage";
        _advanced.Dock=DockStyle.Top;
        _advanced.Padding=new Padding(8,6,8,4);
        _settingsReceiver=new Label { AutoSize=true, Margin=new Padding(3,0,3,10) };
        _advanced.Controls.Add(_settingsReceiver);
        BuildAdvanced();
        pages.Controls.Add(_advanced);
        pages.Controls.Add(general);

        var footer=new TableLayoutPanel { AutoSize=true, Dock=DockStyle.Top, ColumnCount=1, Margin=new Padding(0,9,0,0) };
        footer.ColumnStyles.Add(new(SizeType.Percent,100));
        _settingsStatus=new Label { AutoSize=true, Anchor=AnchorStyles.Left, Visible=false };
        var close=new RoundedButton { Name="CloseSettings", AutoSize=true, DialogResult=DialogResult.Cancel };
        Bind(close,"完成","Done");
        close.Anchor=AnchorStyles.Right;
        footer.Controls.Add(_settingsStatus,0,0);
        footer.Controls.Add(close,0,1);
        footer.SizeChanged+=(_,_)=>_settingsStatus.MaximumSize=new Size(Math.Max(1,footer.ClientSize.Width-_settingsStatus.Margin.Horizontal),0);
        _settingsStatus.TextChanged+=(_,_)=>_settingsStatus.Visible=_settingsStatus.Text.Length!=0;
        layout.Controls.Add(footer,0,2);
        _settingsWindow.CancelButton=close;
        Bind(_settingsWindow,"屏桥设置","ScreenBridge settings");

        var showDevice=false;
        void ShowSettingsPage(bool device)
        {
            showDevice=device;
            general.Visible=!device;
            _advanced.Visible=device;
            UpdateSettingsChoice(generalTab,!device);
            UpdateSettingsChoice(deviceTab,device);
            pages.AutoScrollPosition=Point.Empty;
        }
        generalTab.Click+=(_,_)=>ShowSettingsPage(false);
        deviceTab.Click+=(_,_)=>ShowSettingsPage(true);
        LinkSettingsChoices(generalTab,deviceTab);
        LinkSettingsChoices(chinese,english);
        _translate.Add(()=>{
            UpdateSettingsChoice(generalTab,!showDevice);
            UpdateSettingsChoice(deviceTab,showDevice);
        });

        ScreenBridgeTheme.Apply(_settingsWindow,_primaryAction);
        if(!SystemInformation.HighContrast)
        {
            languages.BackColor=general.GetControlFromPosition(0,0)!.BackColor=Color.Transparent;
            _settingsReceiver.ForeColor=ScreenBridgeTheme.Muted;
        }
        ShowSettingsPage(false);
    }

    static void LinkSettingsChoices(Button first,Button second)
    {
        void MakeArrowAnInput(object? sender,PreviewKeyDownEventArgs e)
        {
            if(e.KeyData is Keys.Left or Keys.Right)e.IsInputKey=true;
        }
        void Choose(object? sender,KeyEventArgs e)
        {
            if(e.KeyData is not (Keys.Left or Keys.Right))return;
            var choice=e.KeyData==Keys.Left?first:second;
            choice.Focus();
            choice.PerformClick();
            e.SuppressKeyPress=true;
        }
        first.PreviewKeyDown+=MakeArrowAnInput;
        second.PreviewKeyDown+=MakeArrowAnInput;
        first.KeyDown+=Choose;
        second.KeyDown+=Choose;
    }

    void OpenSettings()
    {
        if(_settingsWindow.Visible)return;
        _settingsStatus.Text="";
        UpdateSettingsReceiver(_client?.Address.ToString());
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
            button.FlatStyle=FlatStyle.Standard;
            button.BackColor=Color.Transparent;
            button.ForeColor=ScreenBridgeTheme.Ink;
        }
    }

    void UpdateSettingsReceiver(string? address)
    {
        _settingsReceiver.Text=address is null?UiLanguage.Text("添加接收端后可调整设备设置。","Add a receiver to change device settings."):
            UiLanguage.Text($"当前接收端  {address}",$"Current receiver  {address}");
        foreach(var control in _receiverSettings)control.Enabled=address is not null&&!_userBusy;
    }

    void BuildAdvanced()
    {
        var title=SectionTitle("显示方式","Display mode");
        _advanced.Controls.Add(title);
        _layoutMode.Name="DisplayMode";
        _translate.Add(()=>{
            var previous=Math.Max(0,_layoutMode.SelectedIndex);
            _layoutMode.Items.Clear();
            _layoutMode.Items.AddRange([UiLanguage.Text("扩展桌面","Extend desktop"),UiLanguage.Text("复制主屏","Mirror primary")]);
            _layoutMode.SelectedIndex=previous;
        });
        _layoutMode.SelectedIndexChanged+=(_,_)=>{UpdateProfiles();UpdateOutputList();};
        _advanced.Controls.Add(_layoutMode);
        _receiverSettings.Add(_layoutMode);
        _advanced.Controls.Add(_hostStatus);
        _advanced.Controls.Add(_dpi);
        Bind(_experimental,"显示待验收的 2K / 75 Hz 模式","Show experimental 1440p / 75 Hz modes");
        _experimental.CheckedChanged+=(_,_)=>{UpdateProfiles();if(!_renderingOutputs)ChangePreferences(p=>p with {Experimental=_experimental.Checked});};
        _advanced.Controls.Add(_experimental);
        _receiverSettings.Add(_experimental);
        _advanced.Controls.Add(SectionTitle("Windows 与诊断","Windows and diagnostics"));
        var actions=new FlowLayoutPanel { AutoSize=true, Dock=DockStyle.Top, Margin=Padding.Empty };
        _advanced.Controls.Add(actions);
        actions.Controls.Add(ActionButton("Windows 显示设置","Windows display settings",()=>OpenPage("ms-settings:display")));
        actions.Controls.Add(ActionButton("召回窗口","Bring back windows",()=>{
            var count=WindowsDisplay.FindVirtualDisplays().Sum(WindowsDisplay.Recall);
            SetStatus(()=>UiLanguage.Text($"已召回 {count} 个窗口。",$"Windows brought back: {count}."));
            return Task.CompletedTask;
        }));
        var prepare=ActionButton("一键准备 Windows","Prepare Windows",()=>PrepareWindows(SelectedLayout,installDriver:true));
        prepare.Name="PrepareWindows";
        actions.Controls.Add(prepare);
        var pair=ActionButton("视频配对","Pair video",PairVideo);
        actions.Controls.Add(pair);
        _receiverSettings.Add(pair);
        actions.Controls.Add(ActionButton("串流日志","Streaming log",()=>{
            var log=_multi.LatestLogPath()??(File.Exists(_capture.LogPath)?_capture.LogPath:null);
            return log is null ? throw new InvalidOperationException(UiLanguage.Text("尚无串流日志。","No streaming log exists yet.")) : OpenPage(log);
        }));
        if(SetupPayload.Bundled)actions.Controls.Add(ActionButton("允许专用网络连接","Allow private LAN",async()=>{
            await _setup.AllowNetwork(_multi.CapturePaths());
            SetStatus(()=>UiLanguage.Text("已允许专用局域网串流。","Streaming is allowed on private local networks."));
        }));
        var unpair=ActionButton("取消配对","Unpair",Unpair);
        actions.Controls.Add(unpair);
        _receiverSettings.Add(unpair);
        var powerRow=Stack(FlowDirection.LeftToRight);
        powerRow.Controls.AddRange([_idleLabel,_idleTimeout,ActionButton("唤醒屏幕","Wake screen",async()=>{await Client.WakeDisplay();await RefreshBox();})]);
        _advanced.Controls.Add(powerRow);
        _receiverSettings.Add(powerRow);
        _idleTimeout.SelectionChangeCommitted+=async (_,_)=>{
            if(_loadingIdle||_idleTimeout.SelectedIndex<0)return;
            var seconds=IdleOptions[_idleTimeout.SelectedIndex];
            await Act(async()=>{await Client.SetIdleTimeout(seconds);await RefreshBox();},userAction:true);
            if(!IsDisposed)UpdatePowerOptions();
        };
    }

    void UpdateReceiverPicker()
    {
        foreach(var address in _receiverButtons.Keys.Except(_pairedReceivers.Keys).ToArray())
        {
            _receiverButtons[address].Dispose();
            _receiverButtons.Remove(address);
        }
        foreach(var address in _pairedReceivers.Keys.Order(StringComparer.Ordinal))
        {
            if(!_receiverButtons.TryGetValue(address,out var button))
            {
                button=new RoundedButton { Width=ScaleWidth(163), Height=ScaleWidth(54), TextAlign=ContentAlignment.MiddleLeft, Margin=new Padding(0,0,0,6) };
                ScreenBridgeTheme.Apply(button,_primaryAction);
                button.Click+=async (_,_)=>{if(!_userBusy)await Act(()=>OpenReceiver(address),userAction:true);};
                _receiverNavigation.Controls.Add(button);
                _receiverButtons.Add(address,button);
            }
            var selected=address==_client?.Address.ToString();
            var active=_outputControllers[address].Requested;
            var status=_offlineReceivers.Contains(address)?UiLanguage.Text("离线","Offline"):
                active?UiLanguage.Text("扩展桌面","Extending"):_inventories.ContainsKey(address)?UiLanguage.Text("在线","Online"):
                UiLanguage.Text("已配对","Paired");
            button.Text=$"{address}\n{status}";
            button.AccessibleName=$"{address}, {status}";
            button.Enabled=!_userBusy;
            button.Selected=selected;
        }
    }

    async Task OpenReceiver(string address)
    {
        if(address!=_client?.Address.ToString())
        {
            if(_desiredConnection)await Pause();
            SelectReceiver(address);
        }
        await RefreshBox();
    }

    void UpdateDashboard()
    {
        var client=_client;
        var address=client?.Address.ToString();
        _receiverEmptyState.Visible=_pairedReceivers.Count==0;
        _displayWorkspace.Visible=_pairedReceivers.Count>0;
        UpdateSettingsReceiver(address);
        var offline=address is not null&&_offlineReceivers.Contains(address);
        var count=_box?.Displays?.Count(output=>output.Modes is {Length:>0})??0;
        _receiverTitle.Text=address??UiLanguage.Text("局域网扩展屏","LAN displays");
        _receiverStatus.Visible=address is not null&&(_box is not null||offline);
        _receiverStatus.Text=offline?UiLanguage.Text("离线","Offline"):UiLanguage.Text("在线","Online");
        if(!SystemInformation.HighContrast)
        {
            _receiverStatus.ForeColor=offline?ScreenBridgeTheme.Muted:ScreenBridgeTheme.LiveInk;
            _receiverStatus.FillColor=offline?ScreenBridgeTheme.NeutralFill:ScreenBridgeTheme.LiveFill;
        }
        _receiverSummary.Text=address is null?UiLanguage.Text("从左侧添加接收端。","Add a receiver from the sidebar."):
            offline?UiLanguage.Text("显示上次读取的屏幕信息","Showing last known displays"):
            _box is null?UiLanguage.Text("正在读取显示器…","Reading displays…"):
            UiLanguage.Text($"已接入 {count} 块显示器",$"Displays attached: {count}");
        _refreshAction.Visible=client is not null;
        _emptyDisplays.Text=client is null?UiLanguage.Text("配对后可以勾选要扩展的显示器。","Pair a receiver to select displays."):
            offline?UiLanguage.Text("没有已读取的显示器信息。","No previous display information is available."):
            _box is null?UiLanguage.Text("正在读取显示器…","Reading displays…"):
            UiLanguage.Text("当前没有可用的显示器。","No displays are available.");
        _emptyDisplays.Visible=!_outputList.Visible;
        UpdateReceiverPicker();
        UpdateDisplayDetails();
        var saved=client is null?new ReceiverPreferences():_preferences.Read(client);
        var draft=client is null?null:_drafts.GetValueOrDefault(client.Fingerprint);
        var plan=draft??saved.Selected;
        var active=_multi.Requested||_desiredConnection&&_desiredLayout==SelectedLayout;
        var autoWaiting=address is not null&&_resumePending.Contains(address);
        var applying=_multi.Requested&&plan is not null&&!_multi.HasSelection(plan);
        var run=_connectCancellation;
        var outputMode=client is not null&&SelectedLayout=="extend"&&_outputCapability;
        var available=outputMode&&_box is { } box?(saved with { Selected=plan??[] }).Eligible(box).Length:0;
        var adjust=applying||draft is not null&&active;
        var retry=active&&_multi.Errors.Count>0;
        _primaryDisconnect=active&&!adjust&&!retry;
        _planState.Text=!outputMode?"":draft is not null?UiLanguage.Text("有未保存更改","Unsaved changes"):
            saved.Selected is not null?UiLanguage.Text("已保存","Saved"):UiLanguage.Text("未保存","Not saved");
        if(!SystemInformation.HighContrast)_planState.ForeColor=draft is null?ScreenBridgeTheme.Muted:ScreenBridgeTheme.Warning;
        _planSummary.Text=outputMode?UiLanguage.Text($"已选 {plan?.Length??0} 块显示器",$"Selected displays: {plan?.Length??0}"):"";
        var displays=_box?.Displays??[];
        var chosen=(plan??[]).Select(selection=>{
            var output=selection.Resolve(displays);
            if(output is null)return $"{selection.Connector} · {UiLanguage.Text("未接入","Unavailable")}";
            return output.Number>0?UiLanguage.Text($"显示器 {output.Number} · {output.Connector}",$"Display {output.Number} · {output.Connector}"):output.Connector;
        });
        _planScreens.Text=string.Join("   ",chosen);
        _planScreens.Visible=outputMode&&_planScreens.Text.Length>0;
        _planHint.Text=outputMode&&plan is {Length:>0}&&available<plan.Length?UiLanguage.Text("保留暂时未接入的显示器。","Unavailable displays are kept in the plan."):
            outputMode&&saved.ResumeAtSignIn&&!saved.ResumeRequested?UiLanguage.Text("手动连接一次后启用登录自动连接。","Connect once to enable sign-in reconnection."):"";
        _planHint.Visible=_planHint.Text.Length>0;
        _planSummary.Visible=_planState.Visible=outputMode;
        _savePlan.Visible=outputMode&&draft is not null&&run is null;
        _savePlan.Enabled=!_userBusy;
        _disconnectAction.Visible=autoWaiting||active&&(adjust||retry||run is not null);
        _disconnectAction.Enabled=!_userBusy;
        _primaryAction.Text=run is not null?(run.IsCancellationRequested?UiLanguage.Text("正在取消…","Cancelling…"):UiLanguage.Text("取消连接","Cancel connection")):
            adjust?(draft is not null?UiLanguage.Text("保存并应用","Save and apply"):UiLanguage.Text("应用方案","Apply plan")):
            draft is not null&&available>0?UiLanguage.Text("保存并连接","Save and connect"):
            retry?UiLanguage.Text("重试失败显示器","Retry failed displays"):
            active?UiLanguage.Text("断开","Disconnect"):
            available>0?UiLanguage.Text($"连接 {available} 块显示器",available==1?"Connect 1 display":$"Connect {available} displays"):
            UiLanguage.Text("连接","Connect");
        _primaryAction.Enabled=run is not null?!run.IsCancellationRequested:
            !_userBusy&&client is not null&&(_primaryDisconnect||!offline&&_box is not null&&(!outputMode||available>0||active&&plan is []));
        _outputList.ReadOnly=run is not null;
        _signIn.Enabled=_followPower.Enabled=client is not null&&!_userBusy;
    }

    ReceiverPreferences SaveDraft()
    {
        var client=Client;
        var preferences=_preferences.Read(client);
        if(!_drafts.TryGetValue(client.Fingerprint,out var selected))return preferences;
        preferences=preferences with {Selected=selected};
        _preferences.Save(client,preferences);
        _drafts.Remove(client.Fingerprint);
        SetStatus(()=>UiLanguage.Text("已保存默认方案。","Default plan saved."));
        UpdateDashboard();
        return preferences;
    }

    async Task DashboardConnect()
    {
        if(_primaryDisconnect)
        {
            await Pause();
            return;
        }
        await RunConnect(useDraft:true);
    }

    async Task RunConnect(bool useDraft)
    {
        if(_connectCancellation is not null)return;
        using var run=new CancellationTokenSource();
        _connectCancellation=run;
        try
        {
            UpdateDashboard();
            await Connect(run.Token,useDraft);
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
        var current=_expandedDisplay?.Resolve(_box?.Displays??[]);
        if(current is not null)_lastExpandedDisplay=current;
        var display=_expandedDisplay is null?null:current??_lastExpandedDisplay;
        var detailsVisible=display is not null&&_client is not null&&SelectedLayout=="extend"&&_outputCapability;
        _displayDetails.Visible=detailsVisible;
        if(!detailsVisible||display is null)return;
        var output=current is null?null:_box?.Outputs?.FirstOrDefault(item=>item.Connector==display.Connector);
        var native=display.Native??display.Preferred;
        string Describe(Mode? mode)=>mode is {Width:>0,Height:>0}?$"{mode.Width} × {mode.Height} · {mode.Rate:0.##} Hz":UiLanguage.Text("未读取","Unavailable");
        var profile=output?.StreamProfile;
        var dpi=profile is not null?Profiles.RecommendDpi(display,profile):null;
        var text=$"{UiLanguage.Text("显示器","Display")} {display.Number} · {display.Connector}\n\n"+
            $"{UiLanguage.Text("EDID 原生分辨率","EDID native resolution")}    {Describe(native)}\n"+
            $"{UiLanguage.Text("实际输出","Current output")}    {Describe(display.Active?display.Current:null)}\n"+
            $"{UiLanguage.Text("Windows 虚拟屏","Windows virtual display")}    {Describe(_multi.ReadWindowsMode(display.Connector))}\n"+
            $"{UiLanguage.Text("串流模式","Stream mode")}    {Describe(profile is null?null:new Mode(profile.Width,profile.Height,profile.Fps))}";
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

    Task ShowAddReceiver()
    {
        using var dialog=new Form {
            Name="PairReceiver", Text=UiLanguage.Text("添加接收端","Add receiver"), Icon=BrandIcon, Font=Font, AutoScaleMode=AutoScaleMode.Dpi,
            StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(469,315),
            FormBorderStyle=FormBorderStyle.FixedDialog, MinimizeBox=false, MaximizeBox=false, ShowInTaskbar=false
        };
        dialog.HandleCreated+=(_,_)=>WindowChrome.Apply(dialog);
        var body=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=1, Padding=new Padding(18) };
        body.ColumnStyles.Add(new(SizeType.Percent,100));
        dialog.Controls.Add(body);
        var ipLabel=new Label { AutoSize=true, Text=UiLanguage.Text("接收端 IPv4 地址","Receiver IPv4 address") };
        var ip=new TextBox { Name="ReceiverIp", Dock=DockStyle.Top, PlaceholderText="192.168.9.18", AccessibleName=ipLabel.Text };
        var fingerprintLabel=new Label { AutoSize=true, Text=UiLanguage.Text("等待页上的完整设备指纹","Full fingerprint shown on the receiver") };
        var fingerprint=new TextBox { Dock=DockStyle.Top, AccessibleName=fingerprintLabel.Text };
        var codeLabel=new Label { AutoSize=true, Text=UiLanguage.Text("6 位一次性连接码","Six-digit pairing code") };
        var pin=new TextBox { Dock=DockStyle.Top, MaxLength=6, AccessibleName=codeLabel.Text };
        var note=new Label { AutoSize=true, MaximumSize=new Size(416,0), Text=UiLanguage.Text("输入接收端等待页上显示的 IP 地址。","Enter the IP address shown on the receiver’s standby screen.") };
        var actions=new FlowLayoutPanel { AutoSize=true, Dock=DockStyle.Top, FlowDirection=FlowDirection.RightToLeft, WrapContents=false };
        var next=new RoundedButton { AutoSize=true, Text=UiLanguage.Text("继续","Continue") };
        var cancel=new RoundedButton { AutoSize=true, Text=UiLanguage.Text("取消","Cancel"), DialogResult=DialogResult.Cancel };
        actions.Controls.AddRange([next,cancel]);
        body.Controls.AddRange([ipLabel,ip,fingerprintLabel,fingerprint,codeLabel,pin,note,actions]);
        fingerprintLabel.Visible=fingerprint.Visible=codeLabel.Visible=pin.Visible=false;
        dialog.AcceptButton=next;
        dialog.CancelButton=cancel;
        dialog.Shown+=(_,_)=>ip.Focus();
        var pairing=false;
        string? registered=null;
        next.Click+=async (_,_)=>{
            next.Enabled=false;
            cancel.Enabled=false;
            try
            {
                if(!IPAddress.TryParse(ip.Text.Trim(),out var address)||address.AddressFamily!=AddressFamily.InterNetwork||address.ToString()!=ip.Text.Trim())
                    throw new ArgumentException(UiLanguage.Text("请输入有效的 IPv4 地址。","Enter a valid IPv4 address."));
                var key=address.ToString();
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(pairing?15:6));
                if(!pairing&&_pairedReceivers.TryGetValue(key,out var existing))
                {
                    try
                    {
                        await ReadInventory(existing,deadline.Token);
                        registered=key;
                        dialog.DialogResult=DialogResult.OK;
                        return;
                    }
                    catch(Exception error) when(error is HttpRequestException or BoxRequestException or OperationCanceledException)
                    {
                        note.Text=UiLanguage.Text("已保存的身份无法核实。请核对接收端的完整指纹，或返回后查看旧方案。",
                            "Could not verify the saved identity. Check the receiver fingerprint, or go back to view the saved plan.");
                    }
                }
                else if(!pairing)note.Text=UiLanguage.Text("请在接收端等待页核对完整指纹并输入连接码。","Check the full fingerprint and enter the code from the receiver screen.");
                if(!pairing)
                {
                    pairing=true;
                    fingerprintLabel.Visible=fingerprint.Visible=codeLabel.Visible=pin.Visible=true;
                    next.Text=UiLanguage.Text("配对接收端","Pair receiver");
                    fingerprint.Focus();
                    return;
                }
                registered=await PairReceiver(address,fingerprint.Text,pin.Text.Trim(),deadline.Token);
                dialog.DialogResult=DialogResult.OK;
            }
            catch(HttpRequestException)
            {
                note.Text=UiLanguage.Text("无法验证接收端。请检查 IP、网络和完整指纹。","Could not verify the receiver. Check its IP address, network, and full fingerprint.");
            }
            catch(OperationCanceledException)
            {
                note.Text=UiLanguage.Text("接收端响应超时。请检查网络后重试。","Receiver did not respond in time. Check the network and try again.");
            }
            catch(JsonException)
            {
                note.Text=UiLanguage.Text("现有配对或方案文件无法读取，原文件已保留。","Could not read the existing pairing or plan. The original file is retained.");
            }
            catch(Exception error) when(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                note.Text=error.Message;
            }
            finally { if(!dialog.IsDisposed)next.Enabled=cancel.Enabled=true; }
        };
        dialog.FormClosing+=(_,e)=>{if(!next.Enabled&&dialog.DialogResult!=DialogResult.OK)e.Cancel=true;};
        ScreenBridgeTheme.Apply(dialog,next);
        if(dialog.ShowDialog(this)!=DialogResult.OK||registered is null)return Task.CompletedTask;
        return OpenReceiver(registered);
    }

    async Task<string> PairReceiver(IPAddress address,string fingerprint,string pin,CancellationToken cancellation)
    {
        var key=address.ToString();
        using var initial=new BoxClient(key,fingerprint);
        var info=await initial.Info(cancellation);
        var related=_pairedReceivers.Values.Where(client=>client.Fingerprint==initial.Fingerprint).ToArray();
        var old=related.FirstOrDefault(client=>client.Address.Equals(address))??related.FirstOrDefault();
        var oldAddress=old?.Address.ToString();
        var reconnect=oldAddress is not null&&oldAddress!=key&&
            (_outputControllers[oldAddress].Requested||_resumePending.Contains(oldAddress));
        var restoreMigrated=oldAddress is not null&&_launchHidden&&_unverifiedPlans.Contains(oldAddress);
        if(_pairedReceivers.TryGetValue(key,out var replaced)&&replaced.Fingerprint!=initial.Fingerprint&&(_outputControllers[key].Requested||_resumePending.Contains(key)))
            throw new InvalidOperationException(UiLanguage.Text("此地址原有扩展会话仍在工作，请先断开。","A previous session is still extending at this address. Disconnect it first."));

        var preferences=_preferences.Read(initial);
        string token;
        if(old is not null)
        {
            // Legacy address files are adopted only after the old pairing has authenticated.
            using var moved=old.AtAddress(address);
            try
            {
                var status=await moved.Status(cancellation);
                if(!status.Paired||!StringComparer.Ordinal.Equals(status.DeviceId,info.DeviceId))throw new BoxRequestException("AUTH_EXPIRED");
                if(_preferences.AdoptLegacy(old))preferences=_preferences.Read(initial);
                token=old.PairingToken;
            }
            catch(BoxRequestException error) when(info.Pairing&&error.Code=="AUTH_EXPIRED")
            {
                token=await initial.Pair(pin,cancellation);
                _preferences.ArchiveUnverifiedLegacy(old);
            }
        }
        else
        {
            if(!info.Pairing)throw new BoxRequestException("ALREADY_PAIRED");
            token=await initial.Pair(pin,cancellation);
        }

        if(oldAddress!=key)_preferences.ArchiveUnverifiedLegacy(initial);
        SavePairing(PairedFolder(key),key,initial.Fingerprint,token);
        var legacy=LegacyAddress();
        if(_pairedReceivers.Count==0||legacy==key||related.Any(client=>client.Address.ToString()==legacy))
            SavePairing(_settingsFolder,key,initial.Fingerprint,token);
        if(replaced is not null)ForgetReceiverAddress(key);
        var receiver=new BoxClient(key,initial.Fingerprint,token);
        RegisterReceiver(receiver);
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

    void ForgetReceiverAddress(string address)
    {
        _inventories.Remove(address);
        _receiverInfo.Remove(address);
        _offlineReceivers.Remove(address);
        _resumePending.Remove(address);
        _unverifiedPlans.Remove(address);
        _resumeRetry.Remove(address);
        _powerSent.Remove(address);
        if(_outputControllers.Remove(address,out var controller))controller.Dispose();
        if(_pairedReceivers.Remove(address,out var client))
        {
            if(_client==client)_client=null;
            client.Dispose();
        }
    }
}
