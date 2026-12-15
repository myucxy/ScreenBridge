using System.Globalization;
using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow : Window
{
    static readonly IBrush BackgroundBrush = Brush.Parse("#0A1425");
    static readonly IBrush CardBrush = Brush.Parse("#112239");
    static readonly IBrush OutlineBrush = Brush.Parse("#293D56");
    static readonly IBrush MutedBrush = Brush.Parse("#ACC0D5");
    static readonly IBrush AccentBrush = Brush.Parse("#76EAD4");
    static readonly IBrush WarningBrush = Brush.Parse("#FFCE8E");
    readonly string[] arguments;
    readonly bool chinese;
    readonly ListBox receivers = new() { MinHeight = 110, MaxHeight = 335 };
    readonly TextBox address = new() { Watermark = "192.168.9.18", MaxLength = 15 };
    readonly Button scan = new();
    readonly Button lookup = new();
    readonly TextBlock scanStatus = new() { TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush };
    readonly TextBlock resolution = new() { Foreground = MutedBrush };
    readonly NumericUpDown width = new() { Minimum = 320, Maximum = 7680, Increment = 2, FormatString = "0" };
    readonly NumericUpDown height = new() { Minimum = 240, Maximum = 4320, Increment = 2, FormatString = "0" };
    readonly ComboBox preset = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly ComboBox playbackRate = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBox columnRatio = new() { MaxLength = 128, Watermark = "1:2:1" };
    readonly TextBox rowRatio = new() { MaxLength = 128, Watermark = "1:1" };
    readonly ComboBox columnCount = AxisCount(), rowCount = AxisCount();
    static ComboBox AxisCount() => new() { ItemsSource=Enumerable.Range(1,DisplaySplitPlan.MaxAxis).ToArray(), HorizontalAlignment=HorizontalAlignment.Stretch };
    readonly TextBlock columnPixels = new() { Foreground = MutedBrush, TextWrapping=TextWrapping.Wrap };
    readonly TextBlock rowPixels = new() { Foreground = MutedBrush, TextWrapping=TextWrapping.Wrap };
    readonly TextBlock gridSummary = new() { Foreground = AccentBrush };
    readonly TextBlock layoutStatus = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button save = new();
    readonly Button merge = new();
    readonly Button separate = new();
    readonly Button uncheckRegions = new(), loadSplitDraft = new();
    readonly StackPanel regionList = new() { Spacing = 2 };
    readonly RegionCanvas canvas;
    readonly List<ReceiverEntry> devices = [];
    readonly Dictionary<int, RegionRow> visibleRows = [];
    readonly Dictionary<string, Draft> drafts = new(StringComparer.Ordinal);
    readonly HashSet<int> highlighted = [];
    readonly string draftRoot;
    static readonly int[] Rates = [0, 30, 45, 60];
    CancellationTokenSource? scanCancellation;
    ReceiverEntry? selected;
    Mode mode = new(1920, 1080, 60);
    DisplaySplitPlan? plan;
    bool updating, columnsValid = true, rowsValid = true, customGrid;
    bool LayoutLab => arguments.Any(arg => arg is "--smoke" or "--measure");
    bool DashboardLab => arguments.Contains("--dashboard-smoke");
    bool UseDiskDrafts => !LayoutLab&&!DashboardLab;

    sealed record ReceiverEntry(string Id, string Address, string Platform, bool Example, int Width, int Height,
        string? Fingerprint = null, string? DeviceId = null, bool Paired = false, bool CanPair = false);
    sealed record Draft(int Width, int Height, DisplaySplitPlan Plan,int? Rotation=null,bool Shared=false);
    sealed record RegionRow(CheckBox Use, Button Label, TextBlock Size, TextBlock State);

    internal ControllerWindow(string[] args)
    {
        arguments = args;
        chinese = ChooseChinese(args);
        canvas = new RegionCanvas(T("可拖动的分区预览", "Draggable layout preview"));
        if (args.Contains("--measure")) PrepareMeasurement();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        draftRoot = Path.Combine(local, "ScreenBridge.Desktop", "split-drafts");
        var version = typeof(ControllerWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0];
        Title = T("屏桥 · ScreenBridge", "ScreenBridge") + (string.IsNullOrWhiteSpace(version) ? "" : $"  v{version.TrimStart('v','V')}");
        Width = 1120;
        Height = 720;
        MinWidth = 680;
        MinHeight = 460;
        Opened += (_, _) => ClampToWorkingArea();
        PositionChanged += (_, _) => ClampToWorkingArea();
        Background = BackgroundBrush;
        Foreground = TextBrush;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        scan.Content = T("扫描局域网", "Scan LAN");
        lookup.Content = T("查找", "Find");
        save.Content = T("保存草稿", "Save draft");
        save.Background = AccentBrush;
        save.Foreground = BackgroundBrush;
        merge.Content = T("合并选区", "Merge selected");
        separate.Content = T("拆开选区", "Separate");
        preset.ItemsSource = new[] { T("整屏", "Full display"), T("左右 1:1", "Side by side 1:1"),
            T("左右 1:2", "Side by side 1:2"), T("左右 2:1", "Side by side 2:1"),
            T("上下 1:1", "Stacked 1:1"), T("上下 1:2", "Stacked 1:2"), T("九宫格", "3 × 3 grid"), T("自定义", "Custom") };
        playbackRate.ItemsSource = new[] { T("跟随屏幕", "Match display"), "30 fps", "45 fps", "60 fps" };
        ConfigureOperations();
        Content = LayoutLab ? BuildPage() : BuildDashboard();
        if (!LayoutLab&&!DashboardLab) ConfigureDesktopLifetime();

        receivers.SelectionChanged += async (_, _) =>
        {
            if (updating) return;
            SelectReceiver();
            if (!LayoutLab && selected is { } entry) await RunOperation(() => FocusReceiverAsync(entry));
        };
        scan.Click += async (_, _) => await DiscoverAsync();
        lookup.Click += async (_, _) => await FindAsync();
        width.ValueChanged += (_, _) => ChangeDimensions();
        height.ValueChanged += (_, _) => ChangeDimensions();
        // Synchronous changes keep programmatic updates inside the updating guard.
        columnRatio.TextChanging += (_, _) => EditRatio(true);
        rowRatio.TextChanging += (_, _) => EditRatio(false);
        columnCount.SelectionChanged += (_, _) => ChangeCount(true);
        rowCount.SelectionChanged += (_, _) => ChangeCount(false);
        preset.SelectionChanged += (_, _) => ApplyPreset();
        playbackRate.SelectionChanged += (_, _) =>
        {
            if (!updating && plan is not null && playbackRate.SelectedIndex >= 0)
            {
                plan = plan with { PlaybackFps = Rates[playbackRate.SelectedIndex] };
                RefreshLayout();
            }
        };
        canvas.RatioDragged += (columns, weights) => ApplyRatio(columns, weights, true);
        canvas.RegionClicked += (id,add)=>SelectRegion(id,add||editingReceiver);
        canvas.SelectionCleared += () => { if (highlighted.Count > 0) { highlighted.Clear(); RefreshLayout(); } };
        merge.Click += (_, _) => EditRegions(true);
        separate.Click += (_, _) => EditRegions(false);
        save.Click += async (_, _) =>
        {
            if(LayoutLab){SaveDraft();return;}
            if(operation!=null || !ValidAxes || TurnPending || plan==null || activeDisplay==null)return;
            CancelReview();
            if(!DeviceReady || windowsSession is not {} session || selected is not {} entry){StoreLocalDraft();return;}
            var draft=plan;
            await RunOperation(async()=>{
                ApplyDashboardReply(await session.SendAsync(new DesktopCommand("split-save",entry.Address,entry.Fingerprint,DeviceId:entry.DeviceId,Plan:draft)));
                StoreLocalDraft();
            });
        };
        Closed += (_, _) => scanCancellation?.Cancel();

        if (LayoutLab)
        {
            devices.Add(new("sample-phone", "", "android", true, 1920, 1080));
            devices.Add(new("sample-debian", "", "linux", true, 1366, 768));
            devices.Add(new("sample-windows", "", "windows", true, 2560, 1440));
            UpdateReceiverList(devices[0].Id);
        }
        Opened += (_, _) => StartDiagnostics();
    }

    string T(string zh, string en) => chinese ? zh : en;

    Control BuildPage()
    {
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("240,*"), Margin = new Thickness(16), ColumnSpacing = 16 };
        var sidebar = new StackPanel { Spacing = 12 };
        sidebar.Children.Add(new TextBlock { Text = T("屏桥", "ScreenBridge"), FontSize = 27, FontWeight = FontWeight.SemiBold, Foreground = AccentBrush });
        sidebar.Children.Add(new TextBlock { Text = T("接收端", "Receivers"), FontSize = 17, FontWeight = FontWeight.SemiBold });
        var lookupRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        Place(lookupRow, address, 0, 0);
        Place(lookupRow, lookup, 1, 0);
        sidebar.Children.Add(lookupRow);
        sidebar.Children.Add(scan);
        sidebar.Children.Add(scanStatus);
        sidebar.Children.Add(receivers);
        sidebar.Children.Add(OperationsPanel());
        root.Children.Add(Card(new ScrollViewer { Content = sidebar,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }));

        Place(root, BuildSplitEditor(), 1, 0);
        return root;
    }

    Control BuildSplitEditor()
    {
        var main = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 10 };
        var heading = new StackPanel { Spacing = 6 };
        var title=new Grid {ColumnDefinitions=new ColumnDefinitions("*,Auto"),ColumnSpacing=10};
        Place(title, new TextBlock { Text = T("显示拆分", "Display split"), FontSize = 24, FontWeight = FontWeight.SemiBold },0,0);
        Place(title,new StackPanel{HorizontalAlignment=HorizontalAlignment.Right,Children={gridSummary,resolution}},1,0);
        heading.Children.Add(title);
        var source=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),ColumnSpacing=8};
        Place(source,displayChoice,0,0);
        Open(loadSplitDraft,T("载入本机草稿","Load local draft"),()=>{LoadLocalSplitDraft();return Task.CompletedTask;});
        Place(source,loadSplitDraft,1,0);
        heading.Children.Add(source);
        heading.Children.Add(sharedNotice);
        if (LayoutLab || !OperatingSystem.IsWindows()) heading.Children.Add(new TextBlock
        {
            Text = T("未连接设备时，可手动设置预览分辨率。", "Set a preview resolution when the receiver is offline."),
            TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush
        });
        Place(main, heading, 0, 0);

        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*,2*,3*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), ColumnSpacing = 12, RowSpacing = 8 };
        Place(fields, Field(T("布局预设", "Layout preset"), preset), 0, 0);
        Place(fields, Field(T("列数", "Columns"), columnCount), 1, 0);
        Place(fields, Field(T("行数", "Rows"), rowCount), 2, 0);
        Place(fields, Field(T("帧率上限", "Frame-rate limit"), playbackRate), 3, 0);
        if (LayoutLab || !OperatingSystem.IsWindows())
        {
            Place(fields, Field(T("预览宽度", "Preview width"), width), 0, 2, 2);
            Place(fields, Field(T("预览高度", "Preview height"), height), 2, 2, 2);
        }
        else Place(fields, Hint(T("输入比例自动分割，例如列 1:2:1、行 1:1 生成 6 区。修改行列数会重新划分网格。",
            "Ratios split the preview live. Columns 1:2:1 and rows 1:1 make 6 regions. Changing counts resets the grid.")),0,2,4);
        Place(fields, Field(T("列比例 · 从左到右", "Column ratio · left to right"), columnRatio, columnPixels), 0, 1, 2);
        Place(fields, Field(T("行比例 · 从上到下", "Row ratio · top to bottom"), rowRatio, rowPixels), 2, 1, 2);
        Place(main, Card(fields), 0, 1);

        var work = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*"), ColumnSpacing = 10, MinHeight=210 };
        var canvasPane = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10 };
        Place(canvasPane, Section(T("分区预览", "Layout preview")), 0, 0);
        Place(canvasPane, canvas, 0, 1);
        Place(canvasPane, new TextBlock { Text = T("拖动分割线，或点击区域。按住 Ctrl 可多选。", "Drag a divider or click a region. Hold Ctrl for multiple regions."),
            TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush }, 0, 2);
        Place(work, Card(canvasPane), 0, 0);

        var listPane = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10 };
        var listHeader=new Grid {ColumnDefinitions=new ColumnDefinitions("*,Auto")};
        Place(listHeader,Section(T("分区列表", "Regions")),0,0);
        Open(uncheckRegions,T("清空勾选","Uncheck all"),()=>{
            if(plan is not null){plan=plan with {Slots=plan.Slots.Select(s=>s with {Selected=false}).ToArray()};RefreshLayout();}
            return Task.CompletedTask;
        });
        Place(listHeader,uncheckRegions,1,0);
        Place(listPane, listHeader, 0, 0);
        Place(listPane, new ScrollViewer { Content = regionList, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, 0, 1);
        Place(listPane, Buttons(merge,separate), 0, 2);
        Place(work, Card(listPane), 1, 0);
        Place(main, work, 0, 2);

        var footer = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto"), RowSpacing = 6 };
        layoutStatus.VerticalAlignment = VerticalAlignment.Center;
        Place(footer, layoutStatus, 0, 0);
        var actions=Buttons(save);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        Place(footer,actions,0,1);
        Place(main, footer, 0, 3);
        return main;
    }

    static TextBlock Section(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold };
    static Border Card(Control control) => new() { Child = control, Background = CardBrush, BorderBrush = OutlineBrush,
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13), Padding = new Thickness(13) };

    static StackPanel Field(string title, Control input, Control? detail = null)
    {
        AutomationProperties.SetName(input, title);
        var field = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = title, Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap }, input } };
        if (detail is not null) field.Children.Add(detail);
        return field;
    }

    static void Place(Grid grid, Control child, int column, int row, int columns = 1)
    {
        Grid.SetColumn(child, column);
        Grid.SetRow(child, row);
        Grid.SetColumnSpan(child, columns);
        grid.Children.Add(child);
    }

    void UpdateReceiverList(string? current)
    {
        updating = true;
        receivers.ItemsSource = devices.Select(device => new ListBoxItem
        {
            Tag = device,
            Content = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = PlatformName(device.Platform), FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = device.Example ? T("示例", "Sample") : device.Address, Foreground = MutedBrush }
                }
            }
        }).ToArray();
        receivers.SelectedIndex = LayoutLab ? Math.Max(0, devices.FindIndex(item => item.Id == current)) : devices.FindIndex(item => item.Id == current);
        updating = false;
        SelectReceiver();
    }

    string PlatformName(string platform) => platform switch
    {
        "android" => "Android", "windows" => "Windows", "linux" => "Debian / Linux", _ => T("屏桥接收端", "ScreenBridge receiver")
    };

    void SelectReceiver()
    {
        if (updating || receivers.SelectedItem is not ListBoxItem { Tag: ReceiverEntry entry }) return;
        if (selected?.Id == entry.Id) { selected = entry; return; }
        RememberPhysicalPlan();
        if (selected is not null && plan is not null && activeDisplay is null)
            drafts[selected.Id] = new Draft(mode.Width, mode.Height, plan);
        selected = entry;
        ShowReceiverOperations(entry, remember: false);
        if (activeDisplay is not null) return;
        var draft = drafts.GetValueOrDefault(entry.Id) ?? ReadDraft(entry.Id);
        mode = new Mode(draft?.Width ?? entry.Width, draft?.Height ?? entry.Height, 60);
        updating = true;
        width.Value = mode.Width;
        height.Value = mode.Height;
        updating = false;
        plan = draft?.Plan ?? DisplaySplitPlan.Create(Display(), 2, 1) with { ColumnWeights = [1, 2] };
        columnsValid = rowsValid = true;
        highlighted.Clear();
        RefreshLayout(writeInputs: true);
    }

    DisplayInfo Display() => activeDisplay ?? new("preview", 0, 0, mode, [mode], Active: true, Primary: true);

    void ChangeDimensions()
    {
        if (updating || width.Value is null || height.Value is null || plan is null) return;
        var previous = mode;
        mode = new Mode((int)width.Value.Value, (int)height.Value.Value, 60);
        try { plan.Calculate(mode); }
        catch (ArgumentException)
        {
            mode = previous;
            updating = true;
            width.Value = previous.Width;
            height.Value = previous.Height;
            updating = false;
            Message(T("当前比例在该分辨率下无法形成有效分区。", "The current ratio cannot form valid regions at that resolution."), true);
            return;
        }
        if(editingReceiver && activeDisplay!=null && selected?.Paired==false)activeDisplay=activeDisplay with{Current=mode,Modes=[mode]};
        RefreshLayout();
    }

    void ApplyPreset()
    {
        if (updating || plan is null || preset.SelectedIndex < 0) return;
        customGrid=preset.SelectedIndex >= SplitLayoutPresets.Sizes.Length;
        if (customGrid)
        {
            RefreshLayout();
            columnRatio.Focus();
            columnRatio.SelectAll();
            return;
        }
        var (columns, rows) = SplitLayoutPresets.Sizes[preset.SelectedIndex];
        if (plan.ColumnWeights.Length != columns.Length || plan.RowWeights.Length != rows.Length ||
            plan.Slots.Any(slot => slot.Columns > 1 || slot.Rows > 1))
        {
            if(editingReceiver)undoPlan=plan;
            plan = DisplaySplitPlan.Create(Display(), columns.Length, rows.Length) with { PlaybackFps = plan.PlaybackFps };
            highlighted.Clear();
        }
        plan = plan with { ColumnWeights = columns, RowWeights = rows };
        columnsValid = rowsValid = true;
        RefreshLayout(writeInputs: true);
    }

    void ChangeCount(bool columns)
    {
        if(updating || plan is null || (columns?columnCount:rowCount).SelectedItem is not int count)return;
        customGrid=true;
        ApplyRatio(columns,Enumerable.Repeat(1,count).ToArray(),true);
    }

    void EditRatio(bool columns)
    {
        if (updating || plan is null) return;
        var text = (columns ? columnRatio.Text : rowRatio.Text) ?? "";
        if (SplitLayoutPresets.TryParse(text, columns ? mode.Width : mode.Height, out var weights))
        {
            ApplyRatio(columns, weights, false);
            return;
        }
        if (columns) columnsValid = false;
        else rowsValid = false;
        if(editingReceiver){CancelReview();SetEditorResult(null);}
        RefreshFooter(plan.Calculate(mode));
    }

    void ApplyRatio(bool columns, int[] weights, bool writeInput)
    {
        if (plan is null) return;
        if (columns) columnsValid = true;
        else rowsValid = true;
        var next=plan.WithAxis(Display(),columns,weights);
        if(next.Slots!=plan.Slots)
        {
            if(editingReceiver)undoPlan=plan;
            customGrid=true;
            highlighted.Clear();
        }
        plan=next;
        if (writeInput)
        {
            updating = true;
            (columns ? columnRatio : rowRatio).Text = string.Join(':', weights);
            updating = false;
        }
        RefreshLayout();
    }

    void SelectRegion(int id, bool add)
    {
        if (!add) highlighted.Clear();
        if (!highlighted.Add(id)) highlighted.Remove(id);
        RefreshLayout();
    }

    void EditRegions(bool join)
    {
        if (plan is null || !columnsValid || !rowsValid || (join ? highlighted.Count < 2 : highlighted.Count != 1)) return;
        try
        {
            var before=plan;
            plan = join ? plan.Merge(highlighted) : plan.Split(highlighted.Single());
            if(editingReceiver && plan.Slots.Length==1 && join)
            {
                undoPlan=before;plan=DisplaySplitPlan.Create(Display(),1,1);highlighted.Clear();
                RefreshLayout(writeInputs:true);return;
            }
            highlighted.IntersectWith(plan.Slots.Select(slot => slot.Id));
            RefreshLayout();
        }
        catch (ArgumentException) { Message(T("请选择能组成矩形的相邻区域。", "Select adjacent regions that form a rectangle."), true); }
    }

    void RefreshLayout(bool writeInputs = false)
    {
        if (plan is null || selected is null) return;
        if(editingReceiver && !loadingEditor && !writingEditor){CancelReview();SetEditorResult(null);}
        var regions = plan.Calculate(mode);
        if(editingReceiver)regions=regions.OrderBy(r=>r.Y).ThenBy(r=>r.X).ToArray();
        uncheckRegions.IsVisible=regions.Length>1;
        loadSplitDraft.IsVisible=SavedEditorDraft() is not null;
        updating = true;
        try
        {
            if (writeInputs)
            {
                customGrid=false;
                columnRatio.Text = string.Join(':', plan.ColumnWeights);
                rowRatio.Text = string.Join(':', plan.RowWeights);
            }
            preset.SelectedIndex = customGrid ? SplitLayoutPresets.Sizes.Length : SplitLayoutPresets.Identify(plan);
            columnCount.SelectedIndex=plan.ColumnWeights.Length-1;
            rowCount.SelectedIndex=plan.RowWeights.Length-1;
            gridSummary.Text=T($"{plan.ColumnWeights.Length} 列 × {plan.RowWeights.Length} 行 · {regions.Length} 区",
                $"{plan.ColumnWeights.Length} columns × {plan.RowWeights.Length} rows · {regions.Length} regions");
            playbackRate.SelectedIndex = Array.IndexOf(Rates, plan.PlaybackFps);
            resolution.Text = editingReceiver?Metric(mode):$"{PlatformName(selected.Platform)} · {mode.Width} × {mode.Height}";
            columnPixels.Text = AxisPixels(mode.Width, plan.ColumnWeights);
            rowPixels.Text = AxisPixels(mode.Height, plan.RowWeights);
            UpdateRows(regions);
            var receiver = selected is null ? null : inventory.GetValueOrDefault(selected.Id);
            canvas.Update(mode, plan, regions, highlighted, editingReceiver ? regionNames : null,
                receiver?.SplitWidth ?? 3840, receiver?.SplitHeight ?? 2160);
        }
        finally { updating = false; }
        RefreshFooter(regions);
        if(editingReceiver)UpdateEditorActions();
    }

    void ClampToWorkingArea()
    {
        if (DashboardLab || LayoutLab || pseudoMaximized || WindowState == WindowState.Maximized) return;
        var screen = Screens.ScreenFromWindow(this);
        if (screen is null || screen.Scaling <= 0) return;
        var workW = screen.WorkingArea.Width / screen.Scaling;
        var workH = screen.WorkingArea.Height / screen.Scaling;
        if (workW <= 0 || workH <= 0) return;
        MinWidth = Math.Min(680, Math.Max(480, workW - 24));
        MinHeight = Math.Min(460, Math.Max(380, workH - 24));
        if (Width > workW) Width = Math.Max(MinWidth, workW - 12);
        if (Height > workH) Height = Math.Max(MinHeight, workH - 12);
    }

    static string AxisPixels(int length, int[] weights)
    {
        var edges = DisplaySplitPlan.Edges(length, weights);
        return string.Join(" / ", edges.Zip(edges.Skip(1), (from, to) => to - from)) + " px";
    }

    readonly Dictionary<int,string> regionNames=[];
    string RegionName(SplitRegion[] regions,SplitRegion region,int index)
    {
        if(regions.Length==1)return T("整屏","Full");
        if(regions.Length==2)return regions[0].Y==regions[1].Y?
            (region.X==0?T("左区","Left"):T("右区","Right")):(region.Y==0?T("上区","Top"):T("下区","Bottom"));
        return T($"分区 {index+1}",$"Region {index+1}");
    }

    void UpdateRows(SplitRegion[] regions)
    {
        if (!visibleRows.Keys.SequenceEqual(regions.Select(region => region.Id)))
        {
            visibleRows.Clear();
            regionNames.Clear();
            regionList.Children.Clear();
            foreach (var region in regions) AddRow(region.Id);
        }
        var receiver = selected is null ? null : inventory.GetValueOrDefault(selected.Id);
        for(int index=0;index<regions.Length;index++)
        {
            var region=regions[index];
            var row = visibleRows[region.Id];
            if(editingReceiver)
            {
                if(!regionNames.TryGetValue(region.Id,out var name)||regions.Length==2)
                {
                    name=RegionName(regions,region,index);
                    if(!Equals(row.Label.Content,name))
                    {
                        row.Label.Content=name;row.Use.IsEnabled=regions.Length>1;
                        AutomationProperties.SetName(row.Use,T($"启用{name}",$"Enable {name}"));
                        AutomationProperties.SetName(row.Label,T($"选中{name}用于合并或拆开",$"Select {name} to merge or split"));
                    }
                    regionNames[region.Id]=name;
                }
            }
            row.Use.IsChecked = region.Selected;
            row.Label.Background = highlighted.Contains(region.Id) ? OutlineBrush : CardBrush;
            row.Size.Text = $"{region.Width} × {region.Height}";
            var fitsReceiver = receiver is null ||
                (Math.Max(region.Width, region.Height) <= Math.Max(receiver.SplitWidth, receiver.SplitHeight) &&
                 Math.Min(region.Width, region.Height) <= Math.Min(receiver.SplitWidth, receiver.SplitHeight));
            var supported = region.ModeSupported && fitsReceiver;
            row.State.Text = editingReceiver && (supported||Whole)?"":supported ? T("可用", "Supported") : T("尺寸受限", "Size limit");
            row.State.Foreground = supported ? MutedBrush : WarningBrush;
        }
    }

    void AddRow(int id)
    {
        var use = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) };
        AutomationProperties.SetName(use, T($"启用分区 {id}", $"Use region {id}"));
        var label = new Button { Content = id.ToString(), MinWidth = 30 };
        var row = new RegionRow(use, label, new TextBlock(), new TextBlock { FontSize = 11 });
        if(editingReceiver)
        {
            use.MinWidth=24;use.MinHeight=26;label.FontSize=13;label.Padding=new Thickness(5,2);label.MinHeight=26;
            row.Size.FontSize=12;row.Size.VerticalAlignment=row.State.VerticalAlignment=VerticalAlignment.Center;
            row.Size.HorizontalAlignment=HorizontalAlignment.Right;
            row.Size.Margin=new Thickness(0,0,6,0);
            row.State.Margin=new Thickness(0,0,6,0);
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(editingReceiver?"Auto,Auto,*,Auto":"Auto,Auto,*"), ColumnSpacing = 5,
            Children = { new Border { Background = BackgroundBrush, CornerRadius = new CornerRadius(6) } } };
        Grid.SetColumnSpan(grid.Children[0], editingReceiver ? 4 : 3);
        Place(grid, use, 0, 0);
        Place(grid, label, 1, 0);
        if(editingReceiver){Place(grid,row.Size,2,0);Place(grid,row.State,3,0);}
        else Place(grid,new StackPanel { Margin = new Thickness(3), Children = { row.Size, row.State } },2,0);
        regionList.Children.Add(grid);
        visibleRows.Add(id, row);
        label.Click += (_, _) => SelectRegion(id, true);
        use.IsCheckedChanged += (_, _) =>
        {
            if (updating || plan is null) return;
            plan = plan with { Slots = plan.Slots.Select(slot => slot.Id == id ? slot with { Selected = use.IsChecked == true } : slot).ToArray() };
            RefreshLayout();
        };
    }

    void RefreshFooter(SplitRegion[] regions)
    {
        save.IsEnabled = columnsValid && rowsValid && operation is null;
        columnPixels.Foreground=columnsValid?MutedBrush:WarningBrush;
        rowPixels.Foreground=rowsValid?MutedBrush:WarningBrush;
        var device=selected is null?null:inventory.GetValueOrDefault(selected.Id);
        var selectedRegions=regions.Where(region=>region.Selected).ToArray();
        var budget=device?.SplitBudget??0;
        var split=plan is not null&&(plan.ColumnWeights.Length>1||plan.RowWeights.Length>1);
        var limit=device is null?DisplaySplitPlan.MaxAxis:device.Config?.MaxGridAxis??DisplaySplitPlan.LegacyAxis;
        var compatible=plan?.FitsGrid(limit)==true;
        var independent=editingReceiver && device?.Config is {CanShare:true,RegionCapacity:>0};
        validForPlayback=!split || compatible && selectedRegions.Length>0 && (independent||selectedRegions.Length<=2) && selectedRegions.All(region=>region.ModeSupported&&(device is null || Math.Max(region.Width,region.Height)<=Math.Max(device.SplitWidth,device.SplitHeight) && Math.Min(region.Width,region.Height)<=Math.Min(device.SplitWidth,device.SplitHeight))) && (independent||budget<=0||DisplaySplitPlan.MinimumBitrate(regions)<=budget);
        if(!editingReceiver)SetOperationsEnabled();else if(!columnsValid||!rowsValid)UpdateEditorActions();
        merge.IsEnabled = highlighted.Count >= 2 && columnsValid && rowsValid;
        separate.IsEnabled = highlighted.Count == 1 && columnsValid && rowsValid && plan?.Slots.Any(s => highlighted.Contains(s.Id) && (s.Columns > 1 || s.Rows > 1)) == true;
        clearHighlight.IsVisible = highlighted.Count > 0;
        if (!columnsValid || !rowsValid)
        {
            var axis=!columnsValid?T("列比例","Column ratio"):T("行比例","Row ratio");
            Message(T($"{axis}无效。请用冒号分隔 1 至 8 个正数，每段至少 2 像素。已保留上次预览。", $"{axis} is invalid. Use 1–8 positive numbers separated by colons, at least 2 px each. Last preview retained."), true);
            return;
        }
        var count = regions.Count(region => region.Selected);
        var rate = plan?.RegionRate(mode.Rate) ?? mode.Rate;
        if(split && !compatible){Message(T($"接收端仅支持 {limit} × {limit} 网格。修改已自动暂存到本机，升级接收端后再应用。",$"Receiver limit is {limit} × {limit}. Edits are auto-saved locally; update the receiver to apply."),true);return;}
        if(split && count==0){Message(T("请至少启用一个分区。","Enable at least one region."),true);return;}
        if(split && !independent && count>2){Message(T("此版本最多启用 2 区，升级接收端可独立设置更多分区。","This receiver allows two regions. Update it to enable more."),true);return;}
        if (split && !independent && budget > 0 && DisplaySplitPlan.MinimumBitrate(regions) > budget)
        {
            Message(T("已选分区超出接收端码率预算。", "The selected regions exceed the receiver bitrate budget."), warning: true);
            return;
        }
        if(!validForPlayback){Message(T("所选分区尺寸超出范围，请调整比例。","Adjust the ratio to fit the supported sizes."),true);return;}
        Message(T($"选中 {count} 区 · {rate:0.##} fps", $"{count} selected · {rate:0.##} fps"));
    }

    void Message(string value, bool warning = false)
    {
        layoutStatus.Text = value;
        layoutStatus.Foreground = warning ? WarningBrush : MutedBrush;
    }

    Draft? ReadDraft(string id)
    {
        if (!UseDiskDrafts) return null;
        try
        {
            return ReadDraftFile(Path.Combine(draftRoot, id + ".json"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    static Draft? ReadDraftFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        if (file.Length > 16 * 1024) throw new InvalidDataException("Layout draft is too large.");
        var draft = JsonSerializer.Deserialize<Draft>(File.ReadAllText(path));
        if (draft?.Plan is null || draft.Width is < 320 or > 7680 || draft.Height is < 240 or > 4320)
            throw new InvalidDataException("Invalid layout draft.");
        draft.Plan.Calculate(new Mode(draft.Width, draft.Height, 60));
        return draft;
    }

    void SaveDraft()
    {
        if (selected is null || plan is null || !columnsValid || !rowsValid || !UseDiskDrafts) return;
        var draft = new Draft(mode.Width, mode.Height, plan);
        var draftPath = Path.Combine(draftRoot, selected.Id + ".json");
        var temporary = draftPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(draftRoot);
            try { ReadDraftFile(draftPath); }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
            {
                File.Copy(draftPath, draftPath + "." + Guid.NewGuid().ToString("N") + ".bak");
            }
            File.WriteAllText(temporary, JsonSerializer.Serialize(draft));
            File.Move(temporary, draftPath, overwrite: true);
            drafts[selected.Id] = draft;
            Message(T("已保存布局草稿。", "Layout draft saved."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Message(T("无法写入本地草稿。", "Could not write the local draft."), true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    async Task DiscoverAsync()
    {
        if (operation is not null || closing) return;
        if (scanCancellation is not null) { scanCancellation.Cancel(); return; }
        using var run = new CancellationTokenSource();
        scanCancellation = run;
        SetOperationsEnabled();
        scan.Content = T("停止扫描", "Stop scan");
        scanStatus.Text = T("正在扫描局域网…", "Scanning LAN…");
        try
        {
            var found = await ReceiverDiscovery.Find(run.Token);
            foreach (var item in found) AddDiscovered(item);
            if (found.Length > 0) UpdateReceiverList(selected?.Id);
            scanStatus.Text = T($"发现 {found.Length} 个地址。", $"Found {found.Length} addresses.");
        }
        catch (OperationCanceledException) { scanStatus.Text = T("扫描已停止。", "Scan stopped."); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { scanStatus.Text = T("无法读取网络接口。", "Could not read network interfaces."); }
        finally
        {
            scanCancellation = null;
            SetOperationsEnabled();
            scan.Content = T("扫描局域网", "Scan LAN");
        }
    }

    async Task FindAsync()
    {
        if (scanCancellation is not null || operation is not null || closing) return;
        var input = address.Text?.Trim();
        if (!IPAddress.TryParse(input, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString() != input)
        {
            scanStatus.Text = T("请输入接收端 IPv4 地址。", "Enter the receiver IPv4 address.");
            return;
        }
        using var run = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        scanCancellation = run;
        SetOperationsEnabled();
        lookup.IsEnabled = scan.IsEnabled = false;
        scanStatus.Text = T("正在查找接收端…", "Looking up the receiver…");
        try
        {
            var result = await ReceiverDiscovery.Probe(ip, run.Token);
            if (result is null) { scanStatus.Text = T("接收端未响应。", "The receiver did not respond."); return; }
            AddDiscovered(result);
            UpdateReceiverList(ReceiverKey(result));
            scanStatus.Text = selected is { Paired: true }
                ? T("已找到已配对的接收端。", "Found a paired receiver.")
                : OperatingSystem.IsWindows() && selected is { CanPair: true }
                    ? T("已找到接收端。请输入六位配对码。", "Receiver found. Enter its six-digit pairing code.")
                    : T("已找到接收端。可设置预览分辨率。", "Receiver found. You can set the preview resolution.");
        }
        catch (OperationCanceledException) { scanStatus.Text = T("查找已结束。", "Lookup ended."); }
        finally { scanCancellation = null; SetOperationsEnabled(); }
    }

    void AddDiscovered(ReceiverDiscovery.Candidate item)
    {
        var key = ReceiverKey(item);
        var found = new ReceiverEntry(key, item.Address.ToString(), item.Platform ?? "", false, 1920, 1080,
            item.Fingerprint, item.DeviceId, CanPair: item.CanPair);
        var existing = devices.FindIndex(entry => entry.Id == key && (!entry.Paired || entry.Address == found.Address));
        if (existing >= 0) devices[existing] = devices[existing] with { Address = found.Address, Platform = found.Platform };
        else if (!devices.Any(entry => entry.Id == key)) devices.Insert(0, found);
    }

    static string ReceiverKey(ReceiverDiscovery.Candidate item) => $"{item.DeviceId}-{item.Fingerprint}";
}
