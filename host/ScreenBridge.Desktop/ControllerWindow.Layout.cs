using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly TopologyCanvas topologyCanvas = new();
    readonly ComboBox topologyProfiles = new() { MinWidth = 124, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
    readonly ComboBox topologyTilePicker = new() { MinWidth = 88, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly CheckBox topologyRestore = new();
    readonly Button topologyRename = new(), topologyDelete = new(), topologyReset = new(), topologySync = new();
    readonly Button topologyApply = new(), topologySave = new(), topologyIdentify = new();
    readonly Button topologyUndo=new();
    readonly TextBlock topologySelection = Label(12, MutedBrush);
    readonly TextBlock topologyStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = MutedBrush };
    readonly TextBlock topologyDirty = Label(12, WarningBrush);
    readonly TextBlock topologyZoom = new() { Text = "100%", MinWidth = 38, TextAlignment = Avalonia.Media.TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    Control? topologyPage;
    DesktopLayout? topology;
    bool renderingTopology, dirtyTopology, baseDirtyTopology;

    async Task OpenDisplayLayoutAsync()
    {
        if (windowsSession is null) return;
        if (topologyPage is null) topologyPage = BuildDisplayLayoutPage();
        if (topology is null || !dirtyTopology) await SendLayoutAsync("layout-read");
        else if (await ConfirmAsync(T("重新读取 Windows 排列？", "Reload Windows layout?"),
            T("当前有未应用的排列修改。点击「确定」读取最新屏幕排列，点击「取消」保留当前草稿。", "You have unapplied arrangement changes. Confirm to reload from Windows, or Cancel to keep your draft.")))
            await SendLayoutAsync("layout-read");
        LeaveReceiverTools();
        LeaveReceiverEditor();
        workspace.Content = topologyPage;
        RenderReceiverNavigation();
    }

    Control BuildDisplayLayoutPage()
    {
        AutomationProperties.SetName(topologyCanvas, T("显示器排列画布", "Display arrangement canvas"));
        AutomationProperties.SetName(topologyProfiles, T("布局方案", "Layout profile"));
        AutomationProperties.SetName(topologyTilePicker, T("选择要微调位置的屏幕", "Select display to adjust"));
        var root = new Grid { Margin = new Thickness(14, 10), RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8 };
        var title = Section(T("显示布局", "Display layout"));
        title.VerticalAlignment = VerticalAlignment.Center;
        string canvasHelp = T("拖动扩展屏调整位置，滚轮缩放，拖动空白处平移。", "Drag extended displays to arrange them, scroll to zoom, or drag empty space to pan.");
        ToolTip.SetTip(topologyCanvas, canvasHelp);
        AutomationProperties.SetHelpText(topologyCanvas, canvasHelp);

        Open(topologySave, T("另存为…", "Save as…"), () => EditLayoutNameAsync(rename: false));
        Open(topologyRename, T("重命名…", "Rename…"), () => EditLayoutNameAsync(rename: true));
        Open(topologyDelete, T("删除", "Delete"), RemoveLayoutProfileAsync);
        Describe(topologyRename, T("重命名当前方案", "Rename current profile"));
        Describe(topologyDelete, T("删除当前方案", "Delete current profile"));
        Open(topologySync, T("读取 Windows 排列", "Read Windows layout"), async () =>
        {
            if(await CanReplaceLayoutAsync())await RunOperation(()=>SendLayoutAsync("layout-read"));
        });
        Open(topologyReset, T("重置排列", "Reset layout"), async () => {if(await CanReplaceLayoutAsync())await RunOperation(() => SendLayoutAsync("layout-reset"));});
        topologyRestore.Content = T("重连时恢复当前方案", "Restore profile on reconnect");
        topologyRestore.IsCheckedChanged += async (_, _) =>
        {
            if (!renderingTopology) await RunOperation(() => SendLayoutAsync("layout-auto-restore", value: topologyRestore.IsChecked));
        };
        topologyProfiles.SelectionChanged += async (_, _) =>
        {
            if (!renderingTopology && SelectedLayoutProfile() is { } profile)
            {
                if(!await CanReplaceLayoutAsync())
                {
                    renderingTopology=true;
                    try{topologyProfiles.SelectedIndex=Array.FindIndex(topology?.Profiles??[],item=>item.Id==topology?.CurrentProfile);}
                    finally{renderingTopology=false;}
                    return;
                }
                await RunOperation(() => SendLayoutAsync("layout-preview", profile.Id));
            }
        };
        var profileLabel = Small(T("方案", "Profile"));
        var profileFields = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), ColumnSpacing = 8 };
        Place(profileFields, title, 0, 0); Place(profileFields, profileLabel, 1, 0); Place(profileFields, topologyProfiles, 2, 0);
        var profileActions = Line(topologySave, topologyRename, topologyDelete);
        var profileRow = CommandRow(profileFields, profileActions,
            () => title.DesiredSize.Width + profileLabel.DesiredSize.Width + topologyProfiles.MinWidth + 16);
        var windowsActions = Line(topologySync, topologyReset);
        var preferences = Buttons(Line(topologyRestore), topologyDirty);
        var windowsRow = CommandRow(preferences, windowsActions, () => topologyRestore.DesiredSize.Width);
        var header = new StackPanel { Spacing = 4, Children = { profileRow, windowsRow, topologyStatus } };
        topologyDirty.IsVisible = topologyStatus.IsVisible = false;
        Describe(topologyRestore, T("重连时恢复当前布局方案", "Restore the current layout profile on reconnect"));
        Describe(topologySync, T("读取 Windows 排列", "Read Windows layout"));
        var shortHeader = false;
        header.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 510;
            if (shortHeader == compact) return;
            shortHeader = compact;
            topologyRestore.Content = compact ? T("重连恢复", "Auto-restore") : T("重连时恢复当前方案", "Restore profile on reconnect");
            topologySync.Content = compact ? T("读取排列", "Read layout") : T("读取 Windows 排列", "Read Windows layout");
        };
        Place(root, ToolbarCard(header), 0, 0);

        var viewport = new Grid();
        viewport.Children.Add(topologyCanvas);
        var zoom = Line(Tool("−", T("缩小", "Zoom out"), () => topologyCanvas.ZoomBy(1 / 1.22)), topologyZoom,
            Tool("+", T("放大", "Zoom in"), () => topologyCanvas.ZoomBy(1.22)),
            Tool(T("适配", "Fit"), T("适配所有屏幕", "Fit all displays"), topologyCanvas.Fit));
        zoom.Spacing = 3;
        var zoomOverlay = ToolbarCard(zoom);
        zoomOverlay.Padding = new Thickness(4, 3); zoomOverlay.Margin = new Thickness(8);
        zoomOverlay.HorizontalAlignment = HorizontalAlignment.Right; zoomOverlay.VerticalAlignment = VerticalAlignment.Bottom;
        zoomOverlay.SizeChanged += (_, e) => topologyCanvas.SetOverlayClearance(new Size(
            e.NewSize.Width + zoomOverlay.Margin.Right + 8, e.NewSize.Height + zoomOverlay.Margin.Bottom + 8));
        viewport.Children.Add(zoomOverlay);
        Place(root, viewport, 0, 1);
        topologyCanvas.ZoomChanged += value => topologyZoom.Text = $"{value}%";
        topologyCanvas.SelectionChanged += tile =>
        {
            var summary = tile is null
                ? ""
                : $"#{tile.Badge} · {tile.Title} · {tile.Width} × {tile.Height} · ({tile.X}, {tile.Y})";
            topologySelection.Text = tile is null ? "" : $"{tile.Width} × {tile.Height}   ({tile.X}, {tile.Y})";
            ToolTip.SetTip(topologySelection, summary);
            ToolTip.SetTip(topologyTilePicker, tile is null ? null : summary);
            AutomationProperties.SetHelpText(topologyTilePicker, summary);
            AutomationProperties.SetName(topologyCanvas, tile is null ? T("显示器排列画布", "Display arrangement canvas") : $"{T("显示器排列画布", "Display arrangement canvas")} · {summary}");
            if (!renderingTopology && topology is { Tiles: { } tiles })
            {
                renderingTopology = true;
                try { topologyTilePicker.SelectedIndex = tile is null ? -1 : Array.FindIndex(tiles, item => item.Id == tile.Id); }
                finally { renderingTopology = false; }
            }
        };
        topologyTilePicker.SelectionChanged += (_, _) =>
        {
            if (renderingTopology || topology is null || topologyTilePicker.SelectedIndex < 0 || topologyTilePicker.SelectedIndex >= topology.Tiles.Length) return;
            topologyCanvas.SelectTile(topology.Tiles[topologyTilePicker.SelectedIndex].Id);
        };
        topologyCanvas.PositionChanged += () => { dirtyTopology = baseDirtyTopology || topologyCanvas.CanUndo; UpdateTopologyActions(); };

        Open(topologyUndo,T("撤销","Undo"),()=>{topologyCanvas.Undo();return Task.CompletedTask;});
        Open(topologyIdentify, T("识别屏幕", "Identify"), () => RunOperation(() => SendLayoutAsync("layout-identify")));
        Open(topologyApply, T("应用布局", "Apply layout"), () => RunOperation(() => SendLayoutAsync("layout-apply", positions: topologyCanvas.Positions())));
        Primary(topologyApply);
        topologyTilePicker.PlaceholderText = T("选择屏幕以微调", "Select a display to adjust");
        topologyTilePicker.SelectionBoxItemTemplate = new FuncDataTemplate<object>((value, _) =>
            new TextBlock { Text = value?.ToString(), TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
        var nudges = Line(Tool("←", T("向左移动 10 像素", "Move left 10 px"), () => topologyCanvas.NudgeSelected(-10, 0)),
            Tool("→", T("向右移动 10 像素", "Move right 10 px"), () => topologyCanvas.NudgeSelected(10, 0)),
            Tool("↑", T("向上移动 10 像素", "Move up 10 px"), () => topologyCanvas.NudgeSelected(0, -10)),
            Tool("↓", T("向下移动 10 像素", "Move down 10 px"), () => topologyCanvas.NudgeSelected(0, 10)));
        nudges.Spacing = 2;
        nudges.IsEnabled = false;
        topologyCanvas.SelectionChanged += tile => nudges.IsEnabled = tile is { Physical: false };
        var actions = Line(topologyUndo, topologyIdentify, topologyApply);
        actions.Spacing = 4;
        Describe(topologyUndo, T("撤销移动", "Undo move")); Describe(topologyIdentify, T("识别屏幕", "Identify displays"));
        Describe(topologyApply, T("应用布局", "Apply layout"));
        var selectionTools = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left };
        Place(selectionTools, topologyTilePicker, 0, 0); Place(selectionTools, nudges, 1, 0); Place(selectionTools, topologySelection, 2, 0);
        var footer = Pair(selectionTools, actions, 6);
        var compactActions = false;
        footer.SizeChanged += (_, e) =>
        {
            topologySelection.IsVisible = e.NewSize.Width >= 690;
            var compact = e.NewSize.Width < 510;
            if (compactActions == compact) return;
            compactActions = compact;
            topologyUndo.Content = compact ? "↶" : T("撤销", "Undo");
            topologyIdentify.Content = compact ? Symbol("desktop", 16) : T("识别屏幕", "Identify");
            topologyApply.Content = compact ? T("应用", "Apply") : T("应用布局", "Apply layout");
        };
        Place(root, ToolbarCard(footer), 0, 2);
        return root;

        static Border ToolbarCard(Control control) { var card = Card(control); card.Padding = new Thickness(10, 6); return card; }
        static Grid CommandRow(Control left, Control right, Func<double> minimumLeft)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 8 };
            Place(row, left, 0, 0); Place(row, right, 1, 0);
            row.SizeChanged += (_, e) =>
            {
                var stacked = e.NewSize.Width < minimumLeft() + right.DesiredSize.Width + row.ColumnSpacing;
                Grid.SetColumnSpan(left, stacked ? 2 : 1);
                Grid.SetColumn(right, stacked ? 0 : 1); Grid.SetRow(right, stacked ? 1 : 0);
                right.Margin = stacked ? new Thickness(0, 4, 0, 0) : default;
            };
            return row;
        }
        static void Describe(Control control, string text) { AutomationProperties.SetName(control, text); ToolTip.SetTip(control, text); }
        Button Tool(string text, string description, System.Action click)
        {
            var button = new Button { Content = text, MinWidth = 30, MinHeight = 30, Padding = new Thickness(6, 2), HorizontalContentAlignment = HorizontalAlignment.Center };
            Describe(button, description);
            button.Click += (_, _) => click();
            return button;
        }
    }

    async Task SendLayoutAsync(string action, string? profileId = null, string? name = null, bool? value = null, DesktopDisplayPosition[]? positions = null)
    {
        if (windowsSession is not { } session) return;
        try
        {
            var reply = await session.SendAsync(new DesktopCommand(action, Value: value, Positions: positions, Name: name, ProfileId: profileId));
            if (reply.Layout is not { } update) throw new IOException(T("无法读取显示布局。", "Could not read the display layout."));
            ShowTopology(update, replaceTiles: action is not ("layout-rename" or "layout-identify" or "layout-auto-restore"));
        }
        catch (Exception error)
        {
            if (topology is { } current)
            {
                renderingTopology = true;
                try
                {
                    topologyProfiles.SelectedIndex = current.Profiles.Length == 0 ? 0 : Array.FindIndex(current.Profiles, profile => profile.Id == current.CurrentProfile);
                    topologyRestore.IsChecked = current.AutoRestore;
                }
                finally { renderingTopology = false; }
            }
            SetTopologyStatus(error.Message);
            if (error is not InvalidOperationException) throw;
        }
    }

    void ShowTopology(DesktopLayout update, bool replaceTiles)
    {
        topology = update;
        renderingTopology = true;
        try
        {
            topologyProfiles.ItemsSource = update.Profiles.Length == 0 ? [T("默认布局（尚未保存）", "Default layout (unsaved)")] :
                update.Profiles.Select(profile => profile.Name).ToArray();
            topologyProfiles.PlaceholderText = T("选择已保存方案…", "Select a saved profile…");
            topologyProfiles.SelectedIndex = update.Profiles.Length == 0 ? 0 : Array.FindIndex(update.Profiles, profile => profile.Id == update.CurrentProfile);
            topologyRestore.IsChecked = update.AutoRestore;
            topologyTilePicker.ItemsSource = update.Tiles.Select(tile => $"#{tile.Badge} · {tile.Title}").ToArray();
            if (replaceTiles)
            {
                baseDirtyTopology = dirtyTopology = update.Dirty;
                topologyCanvas.SetTiles(update.Tiles);
            }
            topologyTilePicker.SelectedIndex = Array.FindIndex(update.Tiles, tile => tile.Id == topologyCanvas.SelectedTile?.Id);
        }
        finally { renderingTopology = false; }
        SetTopologyStatus(update.Message);
        UpdateTopologyActions();
    }

    void SetTopologyStatus(string? message)
    {
        topologyStatus.Text = message;
        topologyStatus.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    void UpdateTopologyActions()
    {
        if (topologyPage is null) return;
        var enabled = (windowsSession is not null || DashboardLab) && operation is null && !closing;
        var extended = topology?.Tiles.Any(tile => !tile.Physical) == true;
        var hasProfile = topology?.CurrentProfile is not null;
        topologyProfiles.IsEnabled = enabled && topology?.Profiles.Length > 0;
        topologyRename.IsEnabled = topologyDelete.IsEnabled = enabled && hasProfile;
        topologyTilePicker.IsEnabled = enabled && topology?.Tiles.Length > 0;
        topologySave.IsEnabled = topologyReset.IsEnabled = enabled && extended;
        topologyApply.IsEnabled=enabled&&extended&&dirtyTopology;
        topologyUndo.IsEnabled=enabled&&topologyCanvas.CanUndo;
        topologySync.IsEnabled=enabled;
        topologyRestore.IsEnabled = enabled;
        topologyIdentify.IsEnabled = enabled && topology?.Tiles.Length > 0;
        topologyDirty.Text = dirtyTopology ? T("未应用更改", "Unapplied changes") : "";
        topologyDirty.IsVisible = dirtyTopology;
    }

    DesktopLayoutProfile? SelectedLayoutProfile() => topology is { } current &&
        topologyProfiles.SelectedIndex >= 0 && topologyProfiles.SelectedIndex < current.Profiles.Length
        ? current.Profiles[topologyProfiles.SelectedIndex] : null;

    Task<bool> CanReplaceLayoutAsync()=>dirtyTopology?ConfirmAsync(T("丢弃未应用的排列？","Discard changes?"),
        T("继续将替换当前预览。已连接屏幕保持不变。","This replaces the preview. Connected screens stay unchanged.")):Task.FromResult(true);

    async Task EditLayoutNameAsync(bool rename)
    {
        var profile = SelectedLayoutProfile();
        if (rename && profile is null) return;
        var dialog = Dialog(rename ? T("重命名布局方案", "Rename layout profile") : T("另存布局方案", "Save layout profile"), 390);
        var box = new TextBox { MaxLength = 48, Text = rename ? profile!.Name : T("我的布局", "My layout") };
        var ok = Action(T("确定", "OK"), () => string.IsNullOrWhiteSpace(box.Text) ? Task.CompletedTask : Close(box.Text.Trim()));
        Primary(ok);
        ok.IsEnabled = !string.IsNullOrWhiteSpace(box.Text);
        box.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(box.Text);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && ok.IsEnabled) { e.Handled = true; dialog.Close(box.Text!.Trim()); }
            else if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(null); }
        };
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; dialog.Close(null); } };
        dialog.Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children =
        {
            Field(T("方案名称", "Profile name"), box), Buttons(Action(T("取消", "Cancel"), () => Close(null)), ok)
        } };
        dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        if (await dialog.ShowDialog<string?>(this) is not { } name) return;
        await RunOperation(() => rename ? SendLayoutAsync("layout-rename", profile!.Id, name) :
            SendLayoutAsync("layout-save", name: name, positions: topologyCanvas.Positions()));

        Task Close(string? value) { dialog.Close(value); return Task.CompletedTask; }
    }

    async Task RemoveLayoutProfileAsync()
    {
        if (SelectedLayoutProfile() is not { } profile || !await ConfirmAsync(T("删除布局方案", "Delete layout profile"),
            T($"删除布局方案「{profile.Name}」？", $"Delete layout profile “{profile.Name}”?"))) return;
        await RunOperation(() => SendLayoutAsync("layout-delete", profile.Id));
    }

}
