using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly TopologyCanvas topologyCanvas = new();
    readonly ComboBox topologyProfiles = new() { MinWidth = 150 };
    readonly CheckBox topologyRestore = new();
    readonly Button topologyApply = new(), topologySave = new(), topologyRename = new(), topologyDelete = new();
    readonly Button topologySync = new(), topologyReset = new(), topologyIdentify = new();
    readonly Button topologyUndo=new();
    readonly TextBlock topologySelection = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    readonly TextBlock topologyStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = MutedBrush };
    readonly TextBlock topologyDirty = new() { Foreground = WarningBrush };
    readonly TextBlock topologyZoom = new() { Text = "100%", VerticalAlignment = VerticalAlignment.Center };
    Control? topologyPage;
    DesktopLayout? topology;
    bool renderingTopology, dirtyTopology;

    async Task OpenDisplayLayoutAsync()
    {
        if (windowsSession is null) return;
        if (topologyPage is null) topologyPage = BuildDisplayLayoutPage();
        if (topology is null || !dirtyTopology) await SendLayoutAsync("layout-read");
        LeaveReceiverEditor();
        workspace.Content = topologyPage;
        RenderReceiverNavigation();
    }

    Control BuildDisplayLayoutPage()
    {
        AutomationProperties.SetName(topologyCanvas, T("显示器排列画布", "Display arrangement canvas"));
        AutomationProperties.SetName(topologyProfiles, T("布局方案", "Layout profile"));
        var root = new Grid { Margin = new Thickness(22, 21, 22, 16), RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 12 };
        var title = Section(T("显示布局", "Display layout"));
        title.FontSize = 28;
        Place(root, Card(new StackPanel { Spacing = 5, Children = { title, topologyDirty,
            Hint(T("拖动扩展屏调整位置，使用滚轮缩放或拖动空白处平移。", "Drag extended displays to arrange them, scroll to zoom, or drag empty space to pan.")) } }), 0, 0);

        Open(topologySave, T("另存为…", "Save as…"), () => EditLayoutNameAsync(rename: false));
        Open(topologyRename, T("重命名", "Rename"), () => EditLayoutNameAsync(rename: true));
        Open(topologyDelete, T("删除", "Delete"), RemoveLayoutProfileAsync);
        Open(topologySync, T("读取 Windows 排列", "Read Windows layout"), async () =>
        {
            if(await CanReplaceLayoutAsync())await RunOperation(()=>SendLayoutAsync("layout-read"));
        });
        topologyRestore.Content = T("重连时自动恢复当前布局方案", "Auto-restore active layout on reconnect");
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
        var toolbar = new StackPanel { Spacing = 4, Children = { Buttons(Hint(T("布局方案", "Profile")), topologyProfiles,
            topologySave, topologyRename, topologyDelete, topologySync), topologyRestore } };
        Place(root, Card(toolbar), 0, 1);

        var view = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Place(view, topologyCanvas, 0, 0);
        var zoom = Buttons(Action("−", () => ChangeZoom(.82)), topologyZoom, Action("+", () => ChangeZoom(1.22)),
            Action(T("适配", "Fit"), () => { topologyCanvas.Fit(); return Task.CompletedTask; }));
        zoom.HorizontalAlignment = HorizontalAlignment.Right;
        Place(view, zoom, 0, 1);
        Place(root, view, 0, 2);
        topologyCanvas.ZoomChanged += value => topologyZoom.Text = $"{value}%";
        topologyCanvas.SelectionChanged += tile => topologySelection.Text = tile is null
            ? T("点击画布中的显示器查看位置信息。", "Select a display on the canvas to inspect its position.")
            : $"#{tile.Badge} · {tile.Title} · {tile.Width} × {tile.Height} · ({tile.X}, {tile.Y})";
        topologyCanvas.PositionChanged += () => { dirtyTopology = true; UpdateTopologyActions(); };

        Open(topologyUndo,T("撤销","Undo"),()=>{topologyCanvas.Undo();return Task.CompletedTask;});
        Open(topologyReset, T("重置默认", "Reset default"), async () => {if(await CanReplaceLayoutAsync())await RunOperation(() => SendLayoutAsync("layout-reset"));});
        Open(topologyIdentify, T("识别屏幕", "Identify"), () => RunOperation(() => SendLayoutAsync("layout-identify")));
        Open(topologyApply, T("应用布局", "Apply layout"), () => RunOperation(() => SendLayoutAsync("layout-apply", positions: topologyCanvas.Positions())));
        Place(root, Card(new StackPanel { Spacing = 5, Children = { topologySelection, topologyStatus, Buttons(topologyUndo,topologyReset, topologyIdentify, topologyApply) } }), 0, 3);
        return root;

        Task ChangeZoom(double factor) { topologyCanvas.ZoomBy(factor); return Task.CompletedTask; }
    }

    async Task SendLayoutAsync(string action, string? profileId = null, string? name = null, bool? value = null, DesktopDisplayPosition[]? positions = null)
    {
        if (windowsSession is not { } session) return;
        try
        {
            var reply = await session.SendAsync(new DesktopCommand(action, Value: value, Positions: positions, Name: name, ProfileId: profileId));
            if (reply.Layout is not { } update) throw new IOException(T("无法读取显示布局。", "Could not read the display layout."));
            topology = update;
            renderingTopology = true;
            try
            {
                topologyProfiles.ItemsSource = update.Profiles.Length == 0 ? [T("默认布局（尚未保存）", "Default layout (unsaved)")] :
                    update.Profiles.Select(profile => profile.Name).ToArray();
                topologyProfiles.SelectedIndex = Math.Max(0, Array.FindIndex(update.Profiles, profile => profile.Id == update.CurrentProfile));
                topologyRestore.IsChecked = update.AutoRestore;
            }
            finally { renderingTopology = false; }
            if (action is not ("layout-rename" or "layout-identify" or "layout-auto-restore"))
            {
                dirtyTopology = update.Dirty;
                topologyCanvas.SetTiles(update.Tiles);
            }
            topologyStatus.Text = update.Message;
            UpdateTopologyActions();
        }
        catch (InvalidOperationException error) { topologyStatus.Text = error.Message; }
    }

    void UpdateTopologyActions()
    {
        if (topologyPage is null) return;
        var enabled = windowsSession is not null && operation is null && !closing;
        var extended = topology?.Tiles.Any(tile => !tile.Physical) == true;
        var hasProfile = topology?.CurrentProfile is not null;
        topologyProfiles.IsEnabled = topologyRename.IsEnabled = topologyDelete.IsEnabled = enabled && hasProfile;
        topologySave.IsEnabled = topologyReset.IsEnabled = enabled && extended;
        topologyApply.IsEnabled=enabled&&extended&&dirtyTopology;
        topologyUndo.IsEnabled=enabled&&topologyCanvas.CanUndo;
        topologySync.IsEnabled=enabled;
        topologyRestore.IsEnabled = enabled;
        topologyIdentify.IsEnabled = enabled && topology?.Tiles.Length > 0;
        topologyDirty.Text = dirtyTopology ? T("未应用更改", "Unapplied changes") : "";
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
        dialog.Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children =
        {
            Field(T("方案名称", "Profile name"), box), Buttons(Action(T("取消", "Cancel"), () => Close(null)),
                Action(T("确定", "OK"), () => string.IsNullOrWhiteSpace(box.Text) ? Task.CompletedTask : Close(box.Text.Trim())))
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
