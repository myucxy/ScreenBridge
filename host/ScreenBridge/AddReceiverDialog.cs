using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ScreenBridge;

sealed class AddReceiverDialog : Form
{
    enum Page { Manual, Results, Code }
    enum Operation { Open, Pair }
    readonly Func<IPAddress,string,ReceiverDiscovery.Candidate?,CancellationToken,Task<string>> pair;
    readonly Func<ReceiverDiscovery.Candidate,bool> isSaved;
    readonly Func<ReceiverDiscovery.Candidate,CancellationToken,Task<string>> open;
    readonly Func<CancellationToken,IProgress<ReceiverDiscovery.Candidate>,Task<ReceiverDiscovery.Candidate[]>> discover;
    readonly RoundedCard manual=new() { Name="ManualReceiverPage" };
    readonly RoundedCard results=new() { Name="ReceiverScanPage" };
    readonly RoundedCard code=new() { Name="ReceiverCodePage" };
    readonly TextBox ip=new() { Name="ReceiverIp",PlaceholderText="192.168.9.18",MaxLength=32,Dock=DockStyle.Top };
    readonly PairingCodeInput pin=new(T("六位配对码","Six-digit pairing code")) { Dock=DockStyle.Top };
    readonly Label scanStatus=Label("ReceiverScanStatus");
    readonly Label codeStatus=Label("ReceiverPairStatus");
    readonly Label targetLabel=Label("ReceiverTarget");
    readonly RoundedButton scan=Button("ScanReceivers",T("扫描局域网","Scan local network"));
    readonly RoundedButton rescan=Button("RescanReceivers",T("重新扫描","Scan again"));
    readonly RoundedButton manualMatch=Button("MatchManualReceiver",T("匹配","Match"));
    readonly RoundedButton complete=Button("CompleteReceiverPairing",T("完成配对","Complete pairing"));
    readonly RoundedButton back=Button("BackFromReceiverCode",T("返回","Back"));
    readonly RoundedButton manualEntry=Button("BackToManualReceiver",T("手动输入 IP","Enter IP manually"));
    readonly RoundedButton cancel=Button("CancelAddReceiver",T("取消","Cancel"));
    readonly TableLayoutPanel rows=new() { Name="DiscoveredReceivers",ColumnCount=1,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Dock=DockStyle.Top };
    readonly Dictionary<(string DeviceId,string Fingerprint),ReceiverRow> entries=[];
    Page page, codeOrigin;
    IPAddress? target;
    ReceiverDiscovery.Candidate? selected;
    CancellationTokenSource? scanRun;
    CancellationTokenSource? operationRun;
    bool Submitting=>operationRun is not null;
    Control? previousMatch;

    internal string? RegisteredAddress { get; private set; }

    internal AddReceiverDialog(string? initialAddress,Font font,Icon icon,
        Func<IPAddress,string,ReceiverDiscovery.Candidate?,CancellationToken,Task<string>> pair,
        Func<ReceiverDiscovery.Candidate,bool> isSaved,
        Func<ReceiverDiscovery.Candidate,CancellationToken,Task<string>> open,
        Func<CancellationToken,IProgress<ReceiverDiscovery.Candidate>,Task<ReceiverDiscovery.Candidate[]>>? discover=null)
    {
        this.pair=pair;
        this.isSaved=isSaved;
        this.open=open;
        this.discover=discover??((token,progress)=>ReceiverDiscovery.Find(token,progress));
        Name="PairReceiver";
        Text=initialAddress is null?T("添加接收端","Add receiver"):T("重新配对接收端","Re-pair receiver");
        Icon=icon;
        Font=font;
        AutoScaleDimensions=new SizeF(96,96);
        AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=new Size(505,367);
        FormBorderStyle=FormBorderStyle.FixedDialog;
        StartPosition=FormStartPosition.CenterParent;
        MinimizeBox=MaximizeBox=ShowInTaskbar=false;
        CancelButton=cancel;

        SuspendLayout();
        var sheet=Column();
        sheet.Padding=new Padding(18);
        sheet.Dock=DockStyle.Fill;
        sheet.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        sheet.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var pages=new Panel { Dock=DockStyle.Fill };
        pages.Controls.AddRange([manual,results,code]);
        var exit=Actions(cancel);
        exit.Margin=new Padding(0,10,0,0);
        sheet.Controls.Add(pages,0,0);
        sheet.Controls.Add(exit,0,1);
        Controls.Add(sheet);
        BuildManual();
        BuildResults();
        BuildCode();
        manualMatch.Click+=(_,_)=>{if(ParseAddress(ip.Text) is { } address)ShowCode(address,null,Page.Manual);};
        scan.Click+=async (_,_)=>{
            ShowPage(Page.Results);
            if(entries.Count==0)await Scan();else rescan.Focus();
        };
        rescan.Click+=async (_,_)=>{if(scanRun is null)await Scan();else StopScan();};
        cancel.Click+=(_,_)=>{if(operationRun is { } run)run.Cancel();else DialogResult=DialogResult.Cancel;};
        manualEntry.Click+=(_,_)=>{StopScan();ShowPage(Page.Manual);ip.Focus();};
        back.Click+=(_,_)=>{
            pin.Clear();
            ShowPage(codeOrigin);
            if(codeOrigin==Page.Manual)ip.Focus();else if(previousMatch?.Focus()!=true)rescan.Focus();
        };
        complete.Click+=async (_,_)=>await Submit(Operation.Pair);
        ip.TextChanged+=(_,_)=>UpdateActions();
        pin.CodeChanged+=(_,_)=>UpdateActions();
        ip.Text=initialAddress??"";
        ScreenBridgeTheme.Apply(this,manualMatch);
        complete.Primary=true;
        if(!SystemInformation.HighContrast)
        {
            scanStatus.ForeColor=ScreenBridgeTheme.Muted;
            codeStatus.ForeColor=ScreenBridgeTheme.Muted;
        }
        ShowPage(Page.Manual);
        if(initialAddress is not null&&ParseAddress(initialAddress) is { } known)ShowCode(known,null,Page.Manual);
        ResumeLayout();
        Shown+=(_,_)=>{
            Fit(Owner??this,true);
            if(page==Page.Code)pin.FocusEditor();else ip.Focus();
        };
        DpiChanged+=(_,_)=>{WindowChrome.Apply(this);Fit(this,false);};
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowChrome.Apply(this);
        NetworkChange.NetworkAddressChanged+=OnNetworkAddressChanged;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        NetworkChange.NetworkAddressChanged-=OnNetworkAddressChanged;
        base.OnHandleDestroyed(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if(operationRun is { } run&&DialogResult!=DialogResult.OK&&e.CloseReason==CloseReason.UserClosing)
        {
            run.Cancel();
            e.Cancel=true;
        }
        if(e.Cancel)DialogResult=DialogResult.None;
        else StopScan();
    }

    void OnNetworkAddressChanged(object? sender,EventArgs e)
    {
        if(!IsHandleCreated)return;
        try
        {
            BeginInvoke(() =>
            {
                if(IsDisposed||entries.Count==0&&scanRun is null)return;
                StopScan();
                ClearResults();
                scanStatus.Text=T("网络已变化。点击重新扫描。","The network changed. Scan again.");
            });
        }
        catch(InvalidOperationException) { }
    }

    void Fit(Control anchor,bool clamp)=>WindowChrome.ClampToWorkingArea(this,anchor,new Size(505,367),new Size(350,300),resizeToPreferred:true,clampLocation:clamp);

    void BuildManual()
    {
        Configure(manual);
        var heading=Label("ReceiverIpLabel",T("接收端 IPv4 地址","Receiver IPv4 address"));
        ip.AccessibleName=heading.Text;
        manual.Controls.Add(heading,0,0);
        manual.Controls.Add(ip,0,1);
        manual.Controls.Add(Wrapped(manual,T("输入接收端等待页上显示的 IP 地址。","Enter the IP address shown on the receiver’s standby screen.")),0,2);
        manual.Controls.Add(Actions(manualMatch,scan),0,3);
    }

    void BuildResults()
    {
        Configure(results);
        results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        results.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        results.Controls.Add(Label("ReceiverResultsTitle",T("局域网接收端","Receivers on this network")),0,0);
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var list=new Panel { Dock=DockStyle.Fill,AutoScroll=true,Margin=new Padding(0,0,0,6) };
        list.Controls.Add(rows);
        results.Controls.Add(list,0,1);
        BindWrap(scanStatus,results);
        results.Controls.Add(scanStatus,0,2);
        results.Controls.Add(Actions(rescan,manualEntry),0,3);
    }

    void BuildCode()
    {
        Configure(code);
        code.Controls.Add(targetLabel,0,0);
        code.Controls.Add(Wrapped(code,T("输入接收端屏幕上的六位配对码。","Enter the six-digit pairing code shown on the receiver.")),0,1);
        pin.Margin=new Padding(0,2,0,12);
        code.Controls.Add(pin,0,2);
        BindWrap(codeStatus,code);
        code.Controls.Add(codeStatus,0,3);
        code.Controls.Add(Actions(complete,back),0,4);
    }

    void ShowPage(Page next)
    {
        page=next;
        manual.Visible=page==Page.Manual;
        results.Visible=page==Page.Results;
        code.Visible=page==Page.Code;
        AcceptButton=page switch { Page.Manual=>manualMatch, Page.Code=>complete, _=>null };
        UpdateActions();
    }

    void ShowCode(IPAddress address,ReceiverDiscovery.Candidate? candidate,Page origin)
    {
        StopScan();
        target=address;
        selected=candidate;
        codeOrigin=origin;
        targetLabel.Text=T($"接收端 · {address}",$"Receiver · {address}");
        SetMessage(codeStatus,"");
        pin.Clear();
        pin.Error=false;
        ShowPage(Page.Code);
        if(Visible)pin.FocusEditor();
    }

    async Task Scan()
    {
        if(scanRun is not null)return;
        using var run=new CancellationTokenSource();
        scanRun=run;
        ClearResults();
        SetMessage(scanStatus,T("正在扫描局域网…","Scanning the local network…"));
        UpdateActions();
        void Report(ReceiverDiscovery.Candidate candidate)
        {
            if(scanRun!=run||page!=Page.Results||IsDisposed)return;
            var key=(candidate.DeviceId,candidate.Fingerprint);
            if(!entries.TryGetValue(key,out var row))
            {
                row=new ReceiverRow(candidate,isSaved,ActivateRow,LogicalToDeviceUnits(155));
                entries.Add(key,row);
                ScreenBridgeTheme.Apply(row,complete);
                rows.Controls.Add(row,0,rows.RowCount++);
            }
            row.AddAddress(candidate);
        }
        try
        {
            var found=await discover(run.Token,new Progress<ReceiverDiscovery.Candidate>(Report));
            if(scanRun!=run||IsDisposed)return;
            foreach(var candidate in found)Report(candidate);
            SetMessage(scanStatus,entries.Count==0?T("未发现接收端。可重扫或手动输入 IP。","No receivers found. Scan again or enter an IP address."):
                T($"找到 {entries.Count} 台接收端。",$"Receivers found: {entries.Count}."));
        }
        catch(OperationCanceledException) when(run.IsCancellationRequested) { }
        catch(Exception error) when(error is NetworkInformationException or SocketException or UnauthorizedAccessException or OperationCanceledException)
        {
            if(scanRun==run&&!IsDisposed)SetMessage(scanStatus,T("扫描失败。请检查网络后重试。","Scan failed. Check the network and try again."),true);
        }
        finally
        {
            if(scanRun==run)
            {
                scanRun=null;
                if(!IsDisposed)UpdateActions();
            }
        }
    }

    void StopScan()
    {
        if(scanRun is not { } run)return;
        scanRun=null;
        run.Cancel();
        SetMessage(scanStatus,T("扫描已停止。","Scan stopped."));
        UpdateActions();
    }

    void ClearResults()
    {
        rows.SuspendLayout();
        foreach(var row in entries.Values)row.Dispose();
        entries.Clear();
        rows.RowStyles.Clear();
        rows.RowCount=0;
        rows.ResumeLayout();
        previousMatch=null;
    }

    async void ActivateRow(ReceiverDiscovery.Candidate candidate,Control action)
    {
        if(Submitting)return;
        previousMatch=action;
        if(isSaved(candidate))
        {
            StopScan();
            selected=candidate;
            target=candidate.Address;
            await Submit(Operation.Open);
        }
        else if(candidate.CanPair)ShowCode(candidate.Address,candidate,Page.Results);
    }

    async Task Submit(Operation operation)
    {
        if(Submitting||target is not { } address||operation==Operation.Pair&&pin.Code.Length!=6)return;
        using var stop=new CancellationTokenSource();
        operationRun=stop;
        var status=operation==Operation.Open?scanStatus:codeStatus;
        SetMessage(status,operation==Operation.Open?T("正在核对接收端…","Verifying the receiver…"):T("正在配对…","Pairing…"));
        UpdateActions();
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(21));
            RegisteredAddress=operation==Operation.Open?await open(selected!,deadline.Token):await pair(address,pin.Code,selected,deadline.Token);
            DialogResult=DialogResult.OK;
        }
        catch(BoxRequestException error) when(operation==Operation.Open&&error.Code=="AUTH_EXPIRED"&&selected?.CanPair==true)
        {
            ShowCode(address,selected,Page.Results);
            SetMessage(codeStatus,UiLanguage.Error(error.Code),true);
        }
        catch(BoxRequestException error) when(error.Code=="PAIR_TARGET_CHANGED"&&selected is { } changed)
        {
            if(entries.Remove((changed.DeviceId,changed.Fingerprint),out var row))row.Dispose();
            pin.Clear();
            selected=null;
            ShowPage(Page.Results);
            SetMessage(scanStatus,T("接收端已变化，请重新扫描并选择。","The receiver changed. Scan again and select it."),true);
            rescan.Focus();
        }
        catch(BoxRequestException error)
        {
            if(error.Code is "PAIR_CODE_INVALID" or "PAIR_CODE_EXPIRED" or "PAIR_RATE_LIMITED")pin.Clear();
            if(operation==Operation.Pair)pin.Error=true;
            SetMessage(status,UiLanguage.Error(error.Code),true);
        }
        catch(HttpRequestException)
        {
            SetMessage(status,UiLanguage.Error("PAIR_RECEIVER_UNAVAILABLE"),true);
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        catch(OperationCanceledException)
        {
            SetMessage(status,T("接收端响应超时，请检查网络后重试。","The receiver did not respond in time. Check the network and retry."),true);
        }
        catch(JsonException)
        {
            SetMessage(status,T("现有配对或方案文件无法读取。","Could not read the existing pairing or plan."),true);
        }
        catch(Exception error) when(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetMessage(status,error.Message,true);
        }
        finally
        {
            operationRun=null;
            if(!IsDisposed&&DialogResult!=DialogResult.OK)
            {
                UpdateActions();
                if(stop.IsCancellationRequested)DialogResult=DialogResult.Cancel;
                else if(page==Page.Code)pin.FocusEditor();
                else if(previousMatch?.Focus()!=true)rescan.Focus();
            }
        }
    }

    void UpdateActions()
    {
        manualMatch.Enabled=!Submitting&&ParseAddress(ip.Text) is not null;
        complete.Enabled=!Submitting&&pin.Code.Length==6;
        pin.Enabled=back.Enabled=manualEntry.Enabled=rescan.Enabled=!Submitting;
        rows.Enabled=!Submitting;
        scan.Text=entries.Count==0?T("扫描局域网","Scan local network"):T("查看扫描结果","View scan results");
        rescan.Text=scanRun is null?T("重新扫描","Scan again"):T("停止扫描","Stop scan");
    }

    internal static IPAddress? ParseAddress(string text)
    {
        text=text.Trim();
        return IPAddress.TryParse(text,out var address)&&address.AddressFamily==AddressFamily.InterNetwork&&address.ToString()==text?address:null;
    }

    static string T(string zh,string en)=>UiLanguage.Text(zh,en);
    static Label Label(string name,string text="")=>new() { Name=name,Text=text,AutoSize=true,Margin=new Padding(0,0,0,8) };
    static RoundedButton Button(string name,string text)=>new() { Name=name,Text=text,AutoSize=true,MinimumSize=new Size(0,35),Margin=new Padding(8,0,0,4) };
    static TableLayoutPanel Column()=>new() { ColumnCount=1,Margin=Padding.Empty,ColumnStyles={new ColumnStyle(SizeType.Percent,100)} };
    static FlowLayoutPanel Actions(params Control[] controls)
    {
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,FlowDirection=FlowDirection.RightToLeft,Margin=Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    static void Configure(RoundedCard card)
    {
        card.Dock=DockStyle.Fill;
        card.Padding=new Padding(14);
        card.Margin=Padding.Empty;
        card.ColumnCount=1;
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        card.AutoScroll=true;
    }

    static Label Wrapped(Control container,string text)
    {
        var label=Label("ReceiverHint",text);
        BindWrap(label,container);
        return label;
    }

    static void BindWrap(Label label,Control container)
    {
        void Update()=>label.MaximumSize=new Size(Math.Max(1,container.ClientSize.Width-container.Padding.Horizontal-4),0);
        container.ClientSizeChanged+=(_,_)=>Update();
        Update();
    }

    static void SetMessage(Label label,string text,bool warning=false)
    {
        label.Text=text;
        if(!SystemInformation.HighContrast)label.ForeColor=warning?ScreenBridgeTheme.Warning:ScreenBridgeTheme.Muted;
    }

    sealed class ReceiverRow : TableLayoutPanel
    {
        readonly List<ReceiverDiscovery.Candidate> endpoints=[];
        readonly Func<ReceiverDiscovery.Candidate,bool> isSaved;
        readonly Label address=Label("DiscoveredReceiverAddress");
        readonly DarkComboBox addresses=new() { Name="DiscoveredReceiverAddresses",DropDownStyle=ComboBoxStyle.DropDownList,Visible=false };
        readonly RoundedButton match=Button("MatchDiscoveredReceiver",T("匹配","Match"));

        internal ReceiverRow(ReceiverDiscovery.Candidate first,Func<ReceiverDiscovery.Candidate,bool> isSaved,Action<ReceiverDiscovery.Candidate,Control> activate,int addressWidth)
        {
            this.isSaved=isSaved;
            AutoSize=true;
            Dock=DockStyle.Top;
            ColumnCount=2;
            Padding=new Padding(0,4,2,4);
            Margin=new Padding(0,0,0,5);
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var details=Column();
            details.AutoSize=true;
            details.Dock=DockStyle.Top;
            details.Controls.Add(Label("DiscoveredReceiverPlatform",first.Platform switch {
                "android"=>"Android", "windows"=>"Windows", "linux"=>"Linux", _=>T("屏桥接收端","ScreenBridge receiver")
            }),0,0);
            details.Controls.Add(address,0,1);
            addresses.Width=addressWidth;
            details.Controls.Add(addresses,0,2);
            addresses.AccessibleName=T("接收端地址","Receiver address");
            addresses.SelectedIndexChanged+=(_,_)=>UpdateButton();
            match.Anchor=AnchorStyles.Right;
            match.Click+=(_,_)=>{if(Current is { } candidate)activate(candidate,match);};
            Controls.Add(details,0,0);
            Controls.Add(match,1,0);
        }

        ReceiverDiscovery.Candidate? Current=>addresses.SelectedIndex>=0&&addresses.SelectedIndex<endpoints.Count?endpoints[addresses.SelectedIndex]:null;

        internal void AddAddress(ReceiverDiscovery.Candidate candidate)
        {
            if(endpoints.Any(entry=>entry.Address.Equals(candidate.Address)))return;
            endpoints.Add(candidate);
            addresses.Items.Add(candidate.Address.ToString());
            if(endpoints.Count==1)
            {
                address.Text=candidate.Address.ToString();
                addresses.SelectedIndex=0;
            }
            address.Visible=endpoints.Count==1;
            addresses.Visible=endpoints.Count>1;
            UpdateButton();
        }

        void UpdateButton()
        {
            if(Current is not { } candidate)return;
            bool saved=isSaved(candidate);
            match.Enabled=saved||candidate.CanPair;
            match.Text=saved?T("打开","Open"):candidate.CanPair?T("匹配","Match"):T("需升级","Update required");
            match.AccessibleName=$"{match.Text} · {candidate.Address}";
        }
    }
}
