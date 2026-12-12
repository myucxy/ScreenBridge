using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    async Task<DesktopReply> ExecuteDesktopLayoutCommand(DesktopCommand command, CancellationToken cancellation)
    {
        _layoutPageStatus.Text = "";
        switch (command.Action)
        {
            case "layout-read":
                RefreshDisplayLayoutPage(force: true);
                break;
            case "layout-preview":
                var profile = RequireLayoutProfile(command.ProfileId);
                _selectedProfileId = profile.Id;
                RefreshDisplayLayoutPage(force: true, previewProfileId: profile.Id);
                break;
            case "layout-rename":
                _layoutStore.RenameProfile(RequireLayoutProfile(command.ProfileId).Id, RequireLayoutName(command.Name));
                ReloadProfileCombo(command.ProfileId);
                break;
            case "layout-delete":
                _layoutStore.DeleteProfile(RequireLayoutProfile(command.ProfileId).Id);
                _selectedProfileId = null;
                RefreshDisplayLayoutPage(force: true);
                break;
            case "layout-auto-restore":
                _layoutStore.SetAutoRestore(command.Value == true);
                break;
            case "layout-sync":
                await SyncLayoutFromWindows();
                break;
            case "layout-reset":
                RefreshDisplayLayoutPage(force: true);
                ResetCanvasToDefaultRight();
                break;
            case "layout-identify":
                IdentifyConnectedDisplays();
                break;
            case "layout-apply":
                SetDesktopLayoutDraft(command.Positions);
                await ApplyLayoutFromCanvas(cancellation);
                break;
            case "layout-save":
                var name = RequireLayoutName(command.Name);
                SetDesktopLayoutDraft(command.Positions);
                var saved = _layoutStore.CreateProfile(name, _lastLayoutContextKey, BuildEntriesFromCanvas(), makeActive: true);
                _selectedProfileId = saved.Id;
                ReloadProfileCombo(saved.Id);
                break;
            default:
                return new DesktopReply(Error: Text("无法识别布局操作。", "Unknown layout operation."));
        }
        return new DesktopReply(Layout: new DesktopLayout(_layoutCanvas.Tiles.Select(tile => new DesktopLayoutTile(tile.Id, tile.Badge,
            tile.Title, tile.Subtitle, tile.Rect.X, tile.Rect.Y, tile.Rect.Width, tile.Rect.Height, tile.Physical, tile.Primary)).ToArray(),
            _layoutStore.ListProfiles().Select(profile => new DesktopLayoutProfile(profile.Id, profile.Name)).ToArray(),
            _selectedProfileId, _layoutStore.AutoRestore, _layoutDirty, _layoutPageStatus.Text));
    }

    DisplayLayoutProfile RequireLayoutProfile(string? id) => id is not null && _layoutStore.GetProfile(id) is { } profile
        ? profile : throw new InvalidOperationException(Text("布局方案已变化，请刷新布局。", "The layout profile changed. Refresh the layout."));

    static string RequireLayoutName(string? name) => name?.Trim() is { Length: > 0 and <= 48 } text
        ? text : throw new ArgumentException(Text("请输入最多 48 个字符的方案名称。", "Enter a profile name of up to 48 characters."));

    void SetDesktopLayoutDraft(DesktopDisplayPosition[]? positions)
    {
        RefreshDisplayLayoutPage(force: true);
        var available = _layoutCanvas.Tiles.Where(tile => !tile.Physical).Select(tile => tile.Id).ToHashSet(StringComparer.Ordinal);
        if (positions is not { Length: > 0 } || !available.SetEquals(positions.Select(item => item.Id)) ||
            positions.Length != available.Count || positions.Any(item => item.X is < -32768 or > 32768 || item.Y is < -32768 or > 32768))
            throw new InvalidOperationException(Text("Windows 显示器已变化，请重新读取布局。", "Windows displays changed. Reload the layout."));
        var moved = positions.ToDictionary(item => item.Id, StringComparer.Ordinal);
        _layoutCanvas.SetTiles(_layoutCanvas.Tiles.Select(tile => moved.TryGetValue(tile.Id, out var p)
            ? tile with { Rect = tile.Rect with { X = p.X, Y = p.Y } } : tile).ToArray());
        _layoutDirty = true;
    }

}
