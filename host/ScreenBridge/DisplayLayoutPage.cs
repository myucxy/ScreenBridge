using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    enum DashboardView { Receiver, DisplayLayout }

    DashboardView _activeView = DashboardView.Receiver;
    Panel _receiverScroll = null!;
    TableLayoutPanel _displayLayoutPage = null!;
    RoundedButton _openDisplayLayoutButton = null!;

    readonly DisplayLayoutCanvas _layoutCanvas = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    readonly ComboBox _layoutProfileCombo = new DarkComboBox { Width = 212 };
    readonly RoundedButton _saveProfileAsButton = new() { Name = "SaveLayoutProfileAs", AutoSize = true };
    readonly RoundedButton _renameProfileButton = new() { Name = "RenameLayoutProfile", AutoSize = true };
    readonly RoundedButton _deleteProfileButton = new() { Name = "DeleteLayoutProfile", AutoSize = true };
    readonly RoundedButton _syncWindowsLayoutButton = new() { Name = "SyncWindowsLayout", AutoSize = true };
    readonly CheckBox _autoRestoreLayout = new PlanSwitch();
    readonly RoundedButton _resetLayoutButton = new() { Name = "ResetDisplayLayout", AutoSize = true };
    readonly RoundedButton _identifyDisplaysButton = new() { Name = "IdentifyDisplays", AutoSize = true };
    readonly RoundedButton _applyLayoutButton = new() { Name = "ApplyDisplayLayout", AutoSize = true };
    readonly RoundedLabel _layoutDraftBadge = new() { AutoSize = true, Padding = new Padding(9, 4, 9, 4), Visible = false };
    readonly Label _layoutSelectedInfo = new() { AutoSize = true };
    readonly Label _layoutPageStatus = new() { AutoSize = true, Visible = false };
    Action? _relayoutDisplayLayoutPage;

    bool _layoutDirty;
    bool _loadingLayoutProfiles;
    string? _selectedProfileId;
    string _lastLayoutContextKey = "";
    IReadOnlyList<DisplayLayoutProfile> _loadedLayoutProfiles = [];
    UnifiedDisplaySnapshot? _lastLayoutSnapshot;

    void BuildDisplayLayoutPage()
    {
        _displayLayoutPage = new TableLayoutPanel
        {
            Name = "DisplayLayoutPage",
            Dock = DockStyle.Fill,
            Visible = false,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(22, 21, 22, 16),
            Margin = Padding.Empty
        };
        _displayLayoutPage.ColumnStyles.Add(new(SizeType.Percent, 100));
        _displayLayoutPage.RowStyles.Add(new(SizeType.AutoSize));
        _displayLayoutPage.RowStyles.Add(new(SizeType.AutoSize));
        _displayLayoutPage.RowStyles.Add(new(SizeType.Percent, 100));
        _displayLayoutPage.RowStyles.Add(new(SizeType.AutoSize));

        // 1. Header card
        var header = new RoundedCard
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 2,
            Padding = new Padding(20, 14, 18, 13),
            Margin = new Padding(0, 0, 0, 10),
            CornerRadius = 15,
            SurfaceColor = ScreenBridgeTheme.HeaderDeep,
            HighlightColor = ScreenBridgeTheme.HeaderGlow,
            OutlineColor = ScreenBridgeTheme.HeaderBorder
        };
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        header.RowStyles.Add(new(SizeType.AutoSize));
        header.RowStyles.Add(new(SizeType.AutoSize));
        var title = new Label { AutoSize = true, Font = _titleFont, Margin = Padding.Empty };
        Bind(title, "显示布局", "Display layout");
        var subtitle = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        Bind(subtitle,
            "统一管理本机主屏与当前已勾选连接的扩展屏；拖动扩展屏可实时预览吸附落点，支持滚轮缩放与拖动空白平移。",
            "Arrange local and extended displays together. Drag extended screens with live snap preview; use mouse wheel to zoom and drag empty space to pan.");
        _layoutDraftBadge.Anchor = AnchorStyles.Right;
        _layoutDraftBadge.Margin = new Padding(12, 0, 0, 0);
        Bind(_layoutDraftBadge, "未应用更改", "Unapplied changes");
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(_layoutDraftBadge, 1, 0);
        header.Controls.Add(subtitle, 0, 1);
        header.SetColumnSpan(subtitle, 2);
        _displayLayoutPage.Controls.Add(header, 0, 0);

        // 2. Profile & auto-restore toolbar card
        var toolbarCard = new RoundedCard
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(14, 10, 14, 8),
            Margin = new Padding(0, 0, 0, 10)
        };
        toolbarCard.ColumnStyles.Add(new(SizeType.Percent, 100));
        toolbarCard.RowStyles.Add(new(SizeType.AutoSize));
        toolbarCard.RowStyles.Add(new(SizeType.AutoSize));

        var profileRow = new WrappingFlowPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = Padding.Empty
        };
        var profileLabel = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 2) };
        Bind(profileLabel, "布局方案", "Profile");
        _layoutProfileCombo.Anchor = AnchorStyles.Left;
        _layoutProfileCombo.Margin = new Padding(0, 2, 8, 2);
        _layoutProfileCombo.SelectionChangeCommitted += (_, _) => OnLayoutProfileSelected();

        void StyleToolbarBtn(RoundedButton btn, string zh, string en)
        {
            Bind(btn, zh, en);
            btn.Anchor = AnchorStyles.Left;
            btn.Margin = new Padding(0, 2, 6, 2);
            btn.MinimumSize = new Size(0, 31);
        }
        StyleToolbarBtn(_saveProfileAsButton, "另存为…", "Save as…");
        StyleToolbarBtn(_renameProfileButton, "重命名", "Rename");
        StyleToolbarBtn(_deleteProfileButton, "删除", "Delete");
        StyleToolbarBtn(_syncWindowsLayoutButton, "从当前 Windows 同步", "Sync from Windows");

        _saveProfileAsButton.Click += (_, _) => SaveLayoutProfileAs();
        _renameProfileButton.Click += (_, _) => RenameCurrentLayoutProfile();
        _deleteProfileButton.Click += (_, _) => DeleteCurrentLayoutProfile();
        _syncWindowsLayoutButton.Click += async (_, _) => await Act(SyncLayoutFromWindows, userAction: true);

        profileRow.Controls.AddRange([profileLabel, _layoutProfileCombo, _saveProfileAsButton, _renameProfileButton, _deleteProfileButton, _syncWindowsLayoutButton]);
        toolbarCard.Controls.Add(profileRow, 0, 0);

        Bind(_autoRestoreLayout, "重连时自动恢复当前布局方案", "Auto-restore active layout on reconnect");
        _autoRestoreLayout.Dock = DockStyle.Fill;
        _autoRestoreLayout.MinimumSize = new Size(0, 28);
        _autoRestoreLayout.Margin = new Padding(0, 4, 0, 0);
        _autoRestoreLayout.Checked = _layoutStore.AutoRestore;
        _autoRestoreLayout.CheckedChanged += (_, _) =>
        {
            if (!_loadingLayoutProfiles) _layoutStore.SetAutoRestore(_autoRestoreLayout.Checked);
        };
        toolbarCard.Controls.Add(_autoRestoreLayout, 0, 1);
        _displayLayoutPage.Controls.Add(toolbarCard, 0, 1);

        // 3. Interactive Canvas area
        var canvasHost = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 10),
            MinimumSize = new Size(160, 96)
        };
        _layoutCanvas.LayoutChanged += (_, _) =>
        {
            _layoutDirty = true;
            UpdateLayoutActionStates();
        };
        _layoutCanvas.SelectionChanged += (_, tile) => UpdateLayoutSelectedInfo(tile);
        canvasHost.Controls.Add(_layoutCanvas);
        _displayLayoutPage.Controls.Add(canvasHost, 0, 2);

        // 4. Bottom selection details & actions bar
        var footerCard = new RoundedCard
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(14, 10, 14, 10),
            Margin = Padding.Empty
        };
        footerCard.ColumnStyles.Add(new(SizeType.Percent, 100));
        footerCard.ColumnStyles.Add(new(SizeType.AutoSize));
        footerCard.RowStyles.Add(new(SizeType.AutoSize));

        var infoStack = Stack();
        infoStack.Anchor = AnchorStyles.Left;
        _layoutSelectedInfo.Margin = new Padding(0, 0, 12, 0);
        _layoutPageStatus.Margin = new Padding(0, 3, 12, 0);
        _layoutPageStatus.TextChanged += (_, _) =>
        {
            _layoutPageStatus.Visible = _layoutPageStatus.Text.Length > 0;
            _relayoutDisplayLayoutPage?.Invoke();
        };
        infoStack.Controls.AddRange([_layoutSelectedInfo, _layoutPageStatus]);
        footerCard.Controls.Add(infoStack, 0, 0);

        var footerActions = Stack(FlowDirection.LeftToRight);
        footerActions.Anchor = AnchorStyles.Right;
        Bind(_resetLayoutButton, "重置默认", "Reset default");
        Bind(_identifyDisplaysButton, "识别屏幕", "Identify");
        Bind(_applyLayoutButton, "应用布局", "Apply layout");
        foreach (var btn in new[] { _resetLayoutButton, _identifyDisplaysButton, _applyLayoutButton })
        {
            btn.MinimumSize = new Size(0, 34);
            btn.Margin = new Padding(8, 0, 0, 0);
        }
        _resetLayoutButton.Margin = Padding.Empty;
        _resetLayoutButton.Click += (_, _) => ResetCanvasToDefaultRight();
        _identifyDisplaysButton.Click += (_, _) => IdentifyConnectedDisplays();
        _applyLayoutButton.Click += async (_, _) => await Act(() => ApplyLayoutFromCanvas(), userAction: true);

        footerActions.Controls.AddRange([_resetLayoutButton, _identifyDisplaysButton, _applyLayoutButton]);
        footerCard.Controls.Add(footerActions, 1, 0);
        _displayLayoutPage.Controls.Add(footerCard, 0, 3);

        var footerStacked = false;
        void UpdateLayoutPageMetrics()
        {
            var pageWidth = _displayLayoutPage.ClientSize.Width;
            if (pageWidth <= 0) return;
            var cardWidth = Math.Max(200, pageWidth - _displayLayoutPage.Padding.Horizontal);
            subtitle.MaximumSize = new Size(Math.Max(120, cardWidth - header.Padding.Horizontal), 0);

            var shouldStackFooter = cardWidth < ScaleWidth(640);
            if (shouldStackFooter != footerStacked)
            {
                footerStacked = shouldStackFooter;
                footerCard.SuspendLayout();
                footerCard.Controls.Remove(footerActions);
                footerCard.ColumnStyles.Clear();
                footerCard.RowStyles.Clear();
                if (shouldStackFooter)
                {
                    footerCard.ColumnCount = 1;
                    footerCard.RowCount = 2;
                    footerCard.ColumnStyles.Add(new(SizeType.Percent, 100));
                    footerCard.RowStyles.Add(new(SizeType.AutoSize));
                    footerCard.RowStyles.Add(new(SizeType.AutoSize));
                    footerActions.Margin = new Padding(0, 8, 0, 0);
                    footerCard.Controls.Add(footerActions, 0, 1);
                }
                else
                {
                    footerCard.ColumnCount = 2;
                    footerCard.RowCount = 1;
                    footerCard.ColumnStyles.Add(new(SizeType.Percent, 100));
                    footerCard.ColumnStyles.Add(new(SizeType.AutoSize));
                    footerCard.RowStyles.Add(new(SizeType.AutoSize));
                    footerActions.Margin = Padding.Empty;
                    footerCard.Controls.Add(footerActions, 1, 0);
                }
                footerCard.ResumeLayout(false);
            }

            var actionsWidth = footerStacked ? 0 : footerActions.GetPreferredSize(Size.Empty).Width + ScaleWidth(16);
            var infoMaxW = Math.Max(140, cardWidth - footerCard.Padding.Horizontal - actionsWidth - _layoutSelectedInfo.Margin.Horizontal);
            _layoutSelectedInfo.MaximumSize = new Size(infoMaxW, 0);
            _layoutPageStatus.MaximumSize = new Size(infoMaxW, 0);

            _displayLayoutPage.PerformLayout();
            toolbarCard.PerformLayout();
            footerCard.PerformLayout();
        }
        _relayoutDisplayLayoutPage = UpdateLayoutPageMetrics;
        _displayLayoutPage.SizeChanged += (_, _) => UpdateLayoutPageMetrics();
        _displayLayoutPage.VisibleChanged += (_, _) => { if (_displayLayoutPage.Visible) UpdateLayoutPageMetrics(); };

        if (!SystemInformation.HighContrast)
        {
            subtitle.ForeColor = ScreenBridgeTheme.Muted;
            profileLabel.ForeColor = ScreenBridgeTheme.SecondaryInk;
            _layoutDraftBadge.FillColor = ScreenBridgeTheme.DangerSurface;
            _layoutDraftBadge.ForeColor = ScreenBridgeTheme.Warning;
            _layoutSelectedInfo.ForeColor = ScreenBridgeTheme.SecondaryInk;
            _layoutPageStatus.ForeColor = ScreenBridgeTheme.Accent;
        }

        _translate.Add(() =>
        {
            if (_activeView == DashboardView.DisplayLayout)
            {
                RefreshDisplayLayoutPage(force: false);
                UpdateLayoutSelectedInfo(_layoutCanvas.SelectedTile);
                _relayoutDisplayLayoutPage?.Invoke();
            }
        });
    }

    // FlowLayoutPanel whose GetPreferredSize computes exact wrapped row height for the parent's live width,
    // avoiding TableLayoutPanel's classic AutoSize over-expansion bug when WrapContents is enabled.
    sealed class WrappingFlowPanel : FlowLayoutPanel
    {
        public override Size GetPreferredSize(Size proposedSize)
        {
            var availWidth = proposedSize.Width;
            if (availWidth <= 1 || availWidth == int.MaxValue)
            {
                if (Parent is { ClientSize.Width: > 0 } parent)
                    availWidth = Math.Max(120, parent.ClientSize.Width - parent.Padding.Horizontal - Margin.Horizontal);
                else if (Width > 1)
                    availWidth = Width;
                else
                    availWidth = 600;
            }
            var innerWidth = Math.Max(1, availWidth - Padding.Horizontal);
            int curX = 0, curRowH = 0, totalH = 0, maxRowW = 0;
            foreach (Control child in Controls)
            {
                if (!child.Visible) continue;
                var pref = child.AutoSize ? child.GetPreferredSize(Size.Empty) : child.Size;
                var w = Math.Max(pref.Width, child.MinimumSize.Width);
                var h = Math.Max(pref.Height, child.MinimumSize.Height);
                var itemW = w + child.Margin.Horizontal;
                var itemH = h + child.Margin.Vertical;
                if (curX > 0 && curX + itemW > innerWidth)
                {
                    maxRowW = Math.Max(maxRowW, curX);
                    totalH += curRowH;
                    curX = 0;
                    curRowH = 0;
                }
                curX += itemW;
                curRowH = Math.Max(curRowH, itemH);
            }
            maxRowW = Math.Max(maxRowW, curX);
            totalH += curRowH;
            return new Size(maxRowW + Padding.Horizontal, Math.Max(1, totalH + Padding.Vertical));
        }
    }

    void SwitchView(DashboardView view)
    {
        _activeView = view;
        _lastReceiverPickerSignature = null;
        var showLayout = view == DashboardView.DisplayLayout;
        _receiverScroll.Visible = !showLayout;
        _displayLayoutPage.Visible = showLayout;
        _openDisplayLayoutButton.Selected = showLayout;
        if (showLayout)
        {
            if (_openAllDisplaysButton is not null) _openAllDisplaysButton.Selected = false;
            foreach (var button in _receiverButtons.Values) button.Selected = false;
            _layoutPageStatus.Text = "";
            RefreshDisplayLayoutPage(force: !_layoutDirty);
            _relayoutDisplayLayoutPage?.Invoke();
        }
        else
        {
            UpdateReceiverPicker();
        }
    }

    void RefreshDisplayLayoutPageIfClean()
    {
        if (IsDisposed || _displayLayoutPage is null) return;
        if (_activeView != DashboardView.DisplayLayout || _layoutDirty || _layoutCanvas.IsDragging) return;
        RefreshDisplayLayoutPage(force: false);
    }

    void RefreshDisplayLayoutPage(bool force, string? previewProfileId = null)
    {
        var snapshot = CollectUnifiedDisplaySnapshot();
        var contextChanged = snapshot is not null &&
            !string.IsNullOrEmpty(_lastLayoutContextKey) &&
            !StringComparer.Ordinal.Equals(_lastLayoutContextKey, snapshot.PhysicalContextKey);
        _lastLayoutSnapshot = snapshot;
        _lastLayoutContextKey = snapshot?.PhysicalContextKey ?? _lastLayoutContextKey;
        if (contextChanged && !_layoutDirty && previewProfileId is null)
            _selectedProfileId = null;

        ReloadProfileCombo(previewProfileId);

        if (snapshot is null)
        {
            _layoutCanvas.SetTiles([]);
            UpdateLayoutActionStates();
            return;
        }

        var tiles = new List<CanvasDisplayTile>(snapshot.Physicals.Count + snapshot.Extended.Count);
        var number = 1;
        foreach (var p in snapshot.Physicals.OrderByDescending(d => d.Primary).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var title = p.Primary ? Text("本机主屏", "Local primary") : p.Name;
            var subtitle = $"{p.Bounds.Width} × {p.Bounds.Height}  ({p.Bounds.X}, {p.Bounds.Y})";
            tiles.Add(new CanvasDisplayTile(
                Id: $"phys|{p.MonitorId ?? p.Name}",
                Badge: number.ToString(),
                Title: title,
                Subtitle: subtitle,
                Rect: DisplayRect.FromRectangle(p.Bounds),
                Physical: true,
                Primary: p.Primary,
                DeviceName: p.Name));
            number++;
        }

        var previewEntries = previewProfileId is not null
            ? _layoutStore.GetProfile(previewProfileId)?.Entries
            : null;

        if (previewEntries is not null && snapshot.Extended.Count > 0)
        {
            var fixedAnchors = snapshot.Physicals.Select(p => DisplayRect.FromRectangle(p.Bounds)).ToArray();
            var primaryRect = DisplayRect.FromRectangle(snapshot.Primary.Bounds);
            var claimed = new HashSet<int>();
            var edidCounts = snapshot.Extended
                .Where(e => !string.IsNullOrWhiteSpace(e.Key.EdidSha256))
                .GroupBy(e => (e.ReceiverAddress, Edid: e.Key.EdidSha256!.ToLowerInvariant()))
                .ToDictionary(g => g.Key, g => g.Count());
            var movables = new List<MovableDisplay>(snapshot.Extended.Count);
            foreach (var ext in snapshot.Extended)
            {
                var edidCount = string.IsNullOrWhiteSpace(ext.Key.EdidSha256) ? 0 : edidCounts.GetValueOrDefault((ext.ReceiverAddress, ext.Key.EdidSha256.ToLowerInvariant()));
                var idx = DisplayTopologyEngine.MatchEntry(ext.Key, ext.SharedEdid, previewEntries, claimed, edidCount);
                if (idx >= 0)
                {
                    claimed.Add(idx);
                    var entry = previewEntries[idx];
                    movables.Add(new MovableDisplay(ext.TileId, new DisplayRect(entry.X, entry.Y, ext.Width, ext.Height), HasSavedPosition: true));
                }
                else
                {
                    movables.Add(new MovableDisplay(ext.TileId, new DisplayRect(0, 0, ext.Width, ext.Height), HasSavedPosition: false));
                }
            }
            var resolved = DisplayTopologyEngine.ResolveAndCompact(fixedAnchors, primaryRect, movables)
                .ToDictionary(r => r.Id, r => r.Rect, StringComparer.Ordinal);
            foreach (var ext in snapshot.Extended)
            {
                var rect = resolved[ext.TileId];
                tiles.Add(new CanvasDisplayTile(
                    Id: ext.TileId,
                    Badge: number.ToString(),
                    Title: ext.Label,
                    Subtitle: $"{ext.Sublabel}  ({rect.X}, {rect.Y})",
                    Rect: rect,
                    Physical: false,
                    Primary: false,
                    DeviceName: ext.Target.Name));
                number++;
            }
        }
        else
        {
            foreach (var ext in snapshot.Extended)
            {
                var rect = DisplayRect.FromRectangle(ext.Target.Bounds);
                tiles.Add(new CanvasDisplayTile(
                    Id: ext.TileId,
                    Badge: number.ToString(),
                    Title: ext.Label,
                    Subtitle: $"{ext.Sublabel}  ({rect.X}, {rect.Y})",
                    Rect: rect,
                    Physical: false,
                    Primary: false,
                    DeviceName: ext.Target.Name));
                number++;
            }
        }

        if (force) _layoutDirty = previewProfileId is not null && snapshot.Extended.Count > 0;
        _layoutCanvas.SetTiles(tiles);
        UpdateLayoutActionStates();
    }

    void ReloadProfileCombo(string? preferredProfileId = null)
    {
        _loadingLayoutProfiles = true;
        try
        {
            _loadedLayoutProfiles = _layoutStore.ListProfiles();
            var targetId = preferredProfileId ?? _selectedProfileId ?? _layoutStore.GetActiveProfileId(_lastLayoutContextKey);
            if (targetId is null || _loadedLayoutProfiles.All(p => !StringComparer.Ordinal.Equals(p.Id, targetId)))
                targetId = _loadedLayoutProfiles.FirstOrDefault()?.Id;
            _selectedProfileId = targetId;

            _layoutProfileCombo.Items.Clear();
            if (_loadedLayoutProfiles.Count == 0)
            {
                _layoutProfileCombo.Items.Add(Text("默认布局（尚未保存）", "Default layout (unsaved)"));
                _layoutProfileCombo.SelectedIndex = 0;
            }
            else
            {
                foreach (var profile in _loadedLayoutProfiles)
                    _layoutProfileCombo.Items.Add(profile.Name);
                var idx = _loadedLayoutProfiles.ToList().FindIndex(p => StringComparer.Ordinal.Equals(p.Id, _selectedProfileId));
                _layoutProfileCombo.SelectedIndex = Math.Max(0, idx);
            }
            _autoRestoreLayout.Checked = _layoutStore.AutoRestore;
        }
        finally
        {
            _loadingLayoutProfiles = false;
        }
    }

    void OnLayoutProfileSelected()
    {
        if (_loadingLayoutProfiles || _loadedLayoutProfiles.Count == 0) return;
        var idx = _layoutProfileCombo.SelectedIndex;
        if (idx < 0 || idx >= _loadedLayoutProfiles.Count) return;
        var chosen = _loadedLayoutProfiles[idx];
        _selectedProfileId = chosen.Id;
        RefreshDisplayLayoutPage(force: true, previewProfileId: chosen.Id);
        _layoutPageStatus.Text = Text(
            $"已预览方案「{chosen.Name}」，点击「应用布局」立即生效。",
            $"Previewing \"{chosen.Name}\". Click Apply layout to activate.");
        if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Warning;
    }

    void UpdateLayoutSelectedInfo(CanvasDisplayTile? tile)
    {
        if (tile is null)
        {
            _layoutSelectedInfo.Text = Text("点击画布中的显示器查看位置信息。", "Select a display on the canvas to inspect its position.");
            return;
        }
        var role = tile.Physical
            ? (tile.Primary ? Text("本机主屏（固定锚点）", "Local primary (fixed anchor)") : Text("本机显示器（固定锚点）", "Local display (fixed anchor)"))
            : Text("已连接扩展屏（可拖动）", "Connected extended display (draggable)");
        _layoutSelectedInfo.Text = $"#{tile.Badge}  {tile.Title}  ·  {tile.Rect.Width} × {tile.Rect.Height}  ·  ({tile.Rect.X}, {tile.Rect.Y})  ·  {role}";
    }

    void UpdateLayoutActionStates()
    {
        if (_displayLayoutPage is null) return;
        var busy = _userBusy || _connectCancellation is not null;
        var hasExtended = _lastLayoutSnapshot is { Extended.Count: > 0 };
        var hasProfile = _selectedProfileId is not null && _loadedLayoutProfiles.Count > 0;

        _layoutDraftBadge.Visible = _layoutDirty;
        _layoutProfileCombo.Enabled = !busy && _loadedLayoutProfiles.Count > 0;
        _saveProfileAsButton.Enabled = !busy && hasExtended;
        _renameProfileButton.Enabled = !busy && hasProfile;
        _deleteProfileButton.Enabled = !busy && hasProfile;
        _syncWindowsLayoutButton.Enabled = !busy && hasExtended;
        _resetLayoutButton.Enabled = !busy && hasExtended;
        _identifyDisplaysButton.Enabled = !busy && _lastLayoutSnapshot is not null;
        _applyLayoutButton.Enabled = !busy && hasExtended;
    }

    List<DisplayLayoutEntry> BuildEntriesFromCanvas()
    {
        var snapshot = _lastLayoutSnapshot ?? CollectUnifiedDisplaySnapshot();
        if (snapshot is null || snapshot.Extended.Count == 0) return [];
        var rects = _layoutCanvas.ReadExtendedRects();
        var entries = new List<DisplayLayoutEntry>(snapshot.Extended.Count);
        foreach (var ext in snapshot.Extended)
        {
            var rect = rects.TryGetValue(ext.TileId, out var r) ? r : DisplayRect.FromRectangle(ext.Target.Bounds);
            entries.Add(new DisplayLayoutEntry(
                DeviceId: ext.Key.DeviceId,
                ReceiverFingerprint: ext.Key.ReceiverFingerprint,
                Connector: ext.Key.Connector,
                EdidSha256: ext.Key.EdidSha256,
                X: rect.X,
                Y: rect.Y,
                Width: ext.Width,
                Height: ext.Height,
                Rotation: 0));
        }
        return entries;
    }

    async Task ApplyLayoutFromCanvas(CancellationToken cancellation = default)
    {
        var snapshot = CollectUnifiedDisplaySnapshot();
        if (snapshot is null || snapshot.Extended.Count == 0)
        {
            _layoutPageStatus.Text = Text("当前没有已连接的扩展显示器可应用。", "No connected extended displays to apply.");
            if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Warning;
            return;
        }
        var draft = _layoutCanvas.ReadExtendedRects();
        if (!await ApplyUnifiedTopologyAsync(null, [], cancellation, explicitDraft: draft))
            return;

        // Read back post-apply positions and save into active profile (creating default profile if needed).
        var after = CollectUnifiedDisplaySnapshot();
        if (after is not null && after.Extended.Count > 0)
        {
            var savedEntries = after.Extended.Select(ext => new DisplayLayoutEntry(
                DeviceId: ext.Key.DeviceId,
                ReceiverFingerprint: ext.Key.ReceiverFingerprint,
                Connector: ext.Key.Connector,
                EdidSha256: ext.Key.EdidSha256,
                X: ext.Target.Bounds.X,
                Y: ext.Target.Bounds.Y,
                Width: ext.Width,
                Height: ext.Height,
                Rotation: 0)).ToArray();

            var profile = _selectedProfileId is not null ? _layoutStore.GetProfile(_selectedProfileId) : null;
            profile ??= _layoutStore.EnsureActiveProfile(after.PhysicalContextKey, Text("默认布局", "Default layout"));
            _layoutStore.MergeProfileEntries(profile.Id, after.PhysicalContextKey, savedEntries);
            _layoutStore.SetActiveProfile(after.PhysicalContextKey, profile.Id);
            _selectedProfileId = profile.Id;
        }

        _layoutDirty = false;
        RefreshDisplayLayoutPage(force: false);
        _layoutPageStatus.Text = Text("布局已应用并保存到当前方案。", "Display layout applied and saved to the active profile.");
        if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Accent;
    }

    Task SyncLayoutFromWindows()
    {
        var snapshot = CollectUnifiedDisplaySnapshot();
        if (snapshot is null || snapshot.Extended.Count == 0)
        {
            _layoutPageStatus.Text = Text("当前没有已连接的扩展显示器。", "No extended displays are currently connected.");
            if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Warning;
            return Task.CompletedTask;
        }

        var entries = snapshot.Extended.Select(ext => new DisplayLayoutEntry(
            DeviceId: ext.Key.DeviceId,
            ReceiverFingerprint: ext.Key.ReceiverFingerprint,
            Connector: ext.Key.Connector,
            EdidSha256: ext.Key.EdidSha256,
            X: ext.Target.Bounds.X,
            Y: ext.Target.Bounds.Y,
            Width: ext.Width,
            Height: ext.Height,
            Rotation: 0)).ToArray();

        var profile = _selectedProfileId is not null ? _layoutStore.GetProfile(_selectedProfileId) : null;
        profile ??= _layoutStore.EnsureActiveProfile(snapshot.PhysicalContextKey, Text("默认布局", "Default layout"));
        _layoutStore.MergeProfileEntries(profile.Id, snapshot.PhysicalContextKey, entries);
        _layoutStore.SetActiveProfile(snapshot.PhysicalContextKey, profile.Id);
        _selectedProfileId = profile.Id;
        _layoutDirty = false;
        RefreshDisplayLayoutPage(force: false);
        _layoutPageStatus.Text = Text("已从当前 Windows 显示排布同步并保存。", "Synced from current Windows display positions and saved.");
        if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Accent;
        return Task.CompletedTask;
    }

    void ResetCanvasToDefaultRight()
    {
        var snapshot = _lastLayoutSnapshot ?? CollectUnifiedDisplaySnapshot();
        if (snapshot is null || snapshot.Extended.Count == 0) return;

        var fixedAnchors = snapshot.Physicals.Select(p => DisplayRect.FromRectangle(p.Bounds)).ToArray();
        var primaryRect = DisplayRect.FromRectangle(snapshot.Primary.Bounds);
        var movables = snapshot.Extended
            .Select(ext => new MovableDisplay(ext.TileId, new DisplayRect(0, 0, ext.Width, ext.Height), HasSavedPosition: false))
            .ToArray();
        var resolved = DisplayTopologyEngine.ResolveAndCompact(fixedAnchors, primaryRect, movables)
            .ToDictionary(r => r.Id, r => r.Rect, StringComparer.Ordinal);

        var updatedTiles = _layoutCanvas.Tiles.Select(tile =>
        {
            if (tile.Physical || !resolved.TryGetValue(tile.Id, out var rect)) return tile;
            var ext = snapshot.Extended.FirstOrDefault(e => StringComparer.Ordinal.Equals(e.TileId, tile.Id));
            var sub = ext is not null ? $"{ext.Sublabel}  ({rect.X}, {rect.Y})" : tile.Subtitle;
            return tile with { Rect = rect, Subtitle = sub };
        }).ToArray();

        _layoutCanvas.SetTiles(updatedTiles);
        _layoutDirty = true;
        UpdateLayoutActionStates();
        _layoutPageStatus.Text = Text("已重置为默认右侧排列，点击「应用布局」生效。", "Reset to default right-side arrangement. Click Apply layout to activate.");
        if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Warning;
    }

    void IdentifyConnectedDisplays()
    {
        var snapshot = CollectUnifiedDisplaySnapshot();
        if (snapshot is null) return;
        var items = new List<(Rectangle Bounds, string Number, string Title, string Subtitle)>();
        var index = 1;
        foreach (var p in snapshot.Physicals.OrderByDescending(d => d.Primary).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            items.Add((p.Bounds, index.ToString(), p.Primary ? Text("本机主屏", "Local primary") : p.Name, $"{p.Bounds.Width} × {p.Bounds.Height}"));
            index++;
        }
        foreach (var ext in snapshot.Extended)
        {
            items.Add((ext.Target.Bounds, index.ToString(), ext.Label, ext.Sublabel));
            index++;
        }
        DisplayIdentifyOverlay.Show(items);
    }

    void SaveLayoutProfileAs()
    {
        var suggested = Text("我的布局", "My layout");
        var name = PromptProfileName(Text("另存布局方案", "Save layout profile"), Text("方案名称", "Profile name"), suggested);
        if (string.IsNullOrWhiteSpace(name)) return;

        var entries = BuildEntriesFromCanvas();
        var contextKey = _lastLayoutSnapshot?.PhysicalContextKey ?? _lastLayoutContextKey;
        var created = _layoutStore.CreateProfile(name, contextKey, entries, makeActive: true);
        _selectedProfileId = created.Id;
        ReloadProfileCombo(created.Id);
        UpdateLayoutActionStates();
        _layoutPageStatus.Text = Text($"已另存为方案「{created.Name}」。", $"Saved profile \"{created.Name}\".");
        if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Accent;
    }

    void RenameCurrentLayoutProfile()
    {
        if (_selectedProfileId is null) return;
        var current = _layoutStore.GetProfile(_selectedProfileId);
        if (current is null) return;
        var name = PromptProfileName(Text("重命名布局方案", "Rename layout profile"), Text("新名称", "New name"), current.Name);
        if (string.IsNullOrWhiteSpace(name) || StringComparer.Ordinal.Equals(name, current.Name)) return;
        if (_layoutStore.RenameProfile(current.Id, name))
        {
            ReloadProfileCombo(current.Id);
            _layoutPageStatus.Text = Text($"已重命名为「{name}」。", $"Renamed to \"{name}\".");
            if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Accent;
        }
    }

    void DeleteCurrentLayoutProfile()
    {
        if (_selectedProfileId is null) return;
        var current = _layoutStore.GetProfile(_selectedProfileId);
        if (current is null) return;
        var confirm = MessageBox.Show(
            this,
            Text($"确定要删除布局方案「{current.Name}」吗？", $"Delete layout profile \"{current.Name}\"?"),
            Text("删除布局方案", "Delete layout profile"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;
        if (_layoutStore.DeleteProfile(current.Id))
        {
            _selectedProfileId = null;
            _layoutDirty = false;
            RefreshDisplayLayoutPage(force: false);
            _layoutPageStatus.Text = Text($"已删除方案「{current.Name}」。", $"Deleted profile \"{current.Name}\".");
            if (!SystemInformation.HighContrast) _layoutPageStatus.ForeColor = ScreenBridgeTheme.Muted;
        }
    }

    string? PromptProfileName(string title, string promptLabel, string initialValue)
    {
        using var dialog = new Form
        {
            Text = title,
            Icon = BrandIcon,
            Font = _baseFont ?? Font,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(380, 152),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false
        };
        dialog.HandleCreated += (_, _) => WindowChrome.Apply(dialog);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(18) };
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        var label = new Label { AutoSize = true, Text = promptLabel, Margin = new Padding(0, 0, 0, 6) };
        var box = new TextBox { Dock = DockStyle.Top, Text = initialValue, MaxLength = 48, Margin = new Padding(0, 0, 0, 14) };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var ok = new RoundedButton { AutoSize = true, MinimumSize = new Size(80, 34), Margin = new Padding(8, 0, 0, 0), Text = Text("确定", "OK"), DialogResult = DialogResult.OK };
        var cancel = new RoundedButton { AutoSize = true, MinimumSize = new Size(80, 34), Margin = Padding.Empty, Text = Text("取消", "Cancel"), DialogResult = DialogResult.Cancel };
        actions.Controls.AddRange([ok, cancel]);
        panel.Controls.AddRange([label, box, actions]);
        dialog.Controls.Add(panel);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        ScreenBridgeTheme.Apply(dialog, ok);
        if (!SystemInformation.HighContrast) label.ForeColor = ScreenBridgeTheme.SecondaryInk;
        dialog.Shown += (_, _) => { box.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog(this) != DialogResult.OK) return null;
        return box.Text.Trim();
    }
}
