using System.Diagnostics;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed partial class MainWindow
{
    enum DisplayFilterMode { All, Connected, Available, Attention }

    sealed record UnifiedRowTag(string Address, string Fingerprint, OutputSelection? Selection, string RowKey, bool Checkable, string ActionKind);

    sealed record UnifiedDisplayRow(
        string Address,
        string Fingerprint,
        string PlatformTag,
        OutputSelection? Selection,
        DisplayInfo? Display,
        string RowKey,
        string DisplayLabel,
        string OutputText,
        string OutputTooltip,
        string DisplayTooltip,
        string StatusText,
        Color StatusColor,
        string ActionText,
        string ActionKind,
        bool Checked,
        bool Checkable,
        bool Online,
        bool Running,
        bool NeedsRepair,
        bool Busy,
        bool PlaybackBlocked,
        bool CastActive,
        bool PendingAdd,
        string? ErrorText,string? ScalingHint=null);

    string? _receiverFilter;
    DisplayFilterMode _displayFilter = DisplayFilterMode.All;
    string? _expandedRowAddress;
    readonly Dictionary<string, string> _unifiedConnectErrors = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _lastReceiverProbe = new(StringComparer.Ordinal);

    RoundedButton _openAllDisplaysButton = null!;
    readonly RoundedButton _showAllDisplaysButton = new() { Name = "ShowAllDisplays", AutoSize = true, Visible = false };
    readonly RoundedButton _headerAddReceiverButton = new() { Name = "HeaderAddReceiver", AutoSize = true, Visible = false };
    readonly RoundedButton _filterAllChip = new() { Name = "FilterAllDisplays", AutoSize = true };
    readonly RoundedButton _filterConnectedChip = new() { Name = "FilterConnectedDisplays", AutoSize = true };
    readonly RoundedButton _filterAvailableChip = new() { Name = "FilterAvailableDisplays", AutoSize = true };
    readonly RoundedButton _filterAttentionChip = new() { Name = "FilterAttentionDisplays", AutoSize = true };
    readonly RoundedButton _selectAvailableButton = new() { Name = "SelectAvailableDisplays", AutoSize = true };
    readonly RoundedButton _clearSelectionButton = new() { Name = "ClearSelectedDisplays", AutoSize = true };
    readonly RoundedButton _jumpToLayoutButton = new() { Name = "JumpToDisplayLayout" };
    Panel _displayFilterBar = null!;
    Panel _planLayoutDivider = null!;
    readonly Label _unifiedTableHint = new() { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };

    bool IsAllDisplaysMode => _receiverFilter is null;

    bool IsSingleLegacyOrMirrorMode()
    {
        var addr = _receiverFilter ?? _client?.Address.ToString();
        if (addr is null || !_pairedReceivers.ContainsKey(addr)) return false;
        if (SelectedLayout == "mirror") return true;
        if (_receiverFilter is null && _pairedReceivers.Count > 1) return false;
        var info = _receiverInfo.GetValueOrDefault(addr);
        var status = _inventories.GetValueOrDefault(addr);
        return info is not null && !info.OutputStreaming && status?.PlaybackSupported != false;
    }

    ReceiverPreferences SafeReadPreferences(BoxClient client, Dictionary<string, ReceiverPreferences>? cache = null)
    {
        if (cache is not null && cache.TryGetValue(client.Fingerprint, out var cached)) return cached;
        ReceiverPreferences pref;
        try { pref = _preferences.Read(client); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { pref = new ReceiverPreferences(); }
        if (cache is not null) cache[client.Fingerprint] = pref;
        return pref;
    }

    Dictionary<string, ReceiverPreferences> SnapshotPreferences()
    {
        var cache = new Dictionary<string, ReceiverPreferences>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in _pairedReceivers.Values)
            SafeReadPreferences(client, cache);
        return cache;
    }

    bool TryReadPreferences(BoxClient client, out ReceiverPreferences preferences)
    {
        try
        {
            preferences = _preferences.Read(client);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            preferences = new ReceiverPreferences();
            return false;
        }
    }

    string PlatformTagFor(string address) =>
        _receiverInfo.GetValueOrDefault(address)?.Platform switch
        {
            "windows" => "Win64",
            "android" => "Android",
            _ => "Debian"
        };

    List<UnifiedDisplayRow> CollectUnifiedRows(string? addressFilter = null, Dictionary<string, ReceiverPreferences>? prefCache = null)
    {
        var rows = new List<UnifiedDisplayRow>();
        foreach (var address in _pairedReceivers.Keys.Order(StringComparer.Ordinal))
        {
            if (addressFilter is not null && !StringComparer.Ordinal.Equals(address, addressFilter)) continue;
            var client = _pairedReceivers[address];
            var info = _receiverInfo.GetValueOrDefault(address);
            var status = _inventories.GetValueOrDefault(address);
            var ctrl = _outputControllers[address];
            var pref = SafeReadPreferences(client, prefCache);
            var draft = _drafts.GetValueOrDefault(client.Fingerprint);
            var selected = draft ?? pref.Selected ?? [];
            var platform = status?.Config?.Name is {Length:>0} name?name:PlatformTagFor(address);

            var repairReason = _repairReasons.GetValueOrDefault(address);
            var needsRepair = repairReason is not null;
            var offline = !needsRepair && _offlineReceivers.Contains(address);
            var online = !needsRepair && !offline && status is not null;
            var busy = online && status!.Usage == "busy";
            var blocked = online && status!.PlaybackSupported == false;
            var outputStreaming = info?.OutputStreaming ?? (status?.Displays is { Length: > 0 });
            var activeOutputs = ctrl.ActiveOutputs();
            var connectErr = _unifiedConnectErrors.GetValueOrDefault(address);

            var displays = status?.SelectableDisplays.Where(d => d.Modes is { Length: > 0 })
                .OrderBy(d => d.Number == 0 ? int.MaxValue : d.Number)
                .ThenBy(d => d.Connector, StringComparer.Ordinal)
                .ToArray() ?? [];

            if (displays.Length > 0)
            {
                var chosen = status is not null ? (pref with { Selected = selected }).Eligible(status) : [];
                foreach (var display in displays)
                {
                    var sel = OutputSelection.From(display);
                    var remote = status?.Outputs?.FirstOrDefault(o => o.Connector == display.Connector);
                    var regions = chosen.Where(candidate => candidate.Parent == display.Connector).ToArray();
                    var regionalStatus = (status?.Outputs ?? []).Where(output => regions.Any(region => region.Connector == output.Connector)).ToArray();
                    var streamingRegions = regionalStatus.Count(output => output.State == "streaming");
                    var isOccupied = remote?.Occupied == true || StringComparer.Ordinal.Equals(remote?.State, "in_use");
                    var isChecked = chosen.Contains(display) || regions.Length > 0 || isOccupied && selected.Contains(sel);
                    var running = !isOccupied && ctrl.Requested && (
                        remote?.State is "starting" or "rendering_unverified" or "streaming" or "video_pairing" ||
                        regionalStatus.Any(output => output.State is "starting" or "streaming" or "video_pairing") ||
                        activeOutputs.Any(a => a.Connector == display.Connector || regions.Any(region => region.Connector == a.Connector)));
                    var castOnDisplay = status?.ExternalCast is { State: "active" } cast && cast.Connector == display.Connector ? cast : null;
                    var regionalError = regionalStatus.Select(output => output.LastError).FirstOrDefault(error => !string.IsNullOrEmpty(error));
                    var outputErr = isOccupied ? null : (ctrl.Errors.GetValueOrDefault(display.Connector)
                        ?? (remote?.LastError is { Length: > 0 } code ? Error(code) : null)
                        ?? regions.Select(region => ctrl.Errors.GetValueOrDefault(region.Connector)).OfType<string>().FirstOrDefault()
                        ?? (regionalError is null ? null : Error(regionalError))
                        ?? connectErr);
                    var canCheck = !needsRepair && !busy && !isOccupied && !blocked && outputStreaming && SelectedLayout == "extend" && status?.Config?.Rotating!=display.Connector;
                    var pendingAdd = isChecked && !running && online && canCheck && !display.LinkBad;

                    var stream = online && !isOccupied && OwnsOutput(address, display.Connector) ? remote?.StreamProfile : null;
                    var mode = stream is { } prof ? new Mode(prof.Width, prof.Height, prof.Fps) : display.Preferred ?? display.Current;
                    var physical = display.Current;
                    var native = display.Native ?? display.Preferred ?? physical;
                    var compatible = display.Active && native is { Width: > 0, Height: > 0 } && (physical.Width != native.Width || physical.Height != native.Height);
                    var outputText = display.Active && physical.Width > 0
                        ? $"{physical.Width} × {physical.Height}\n{physical.Rate:0.##} Hz" + (compatible ? Text(" · 兼容", " · Compat") : "")
                        : "—";

                    var dpi = Profiles.RecommendDpi(display, new Profile(mode.Width, mode.Height, (int)Math.Round(mode.Rate), 0));
                    var streamTip = stream is null ? "" : Text($"串流 {mode.Width} × {mode.Height} @ {mode.Rate:0.##} Hz", $"Stream {mode.Width} × {mode.Height} @ {mode.Rate:0.##} Hz");
                    if (regions.Length > 0)
                        streamTip = string.Join("\n", regions.Select(region => Text($"分区 {region.Number} · ", $"Region {region.Number} · ") +
                            $"{region.Current.Width} × {region.Current.Height} @ {region.Current.Rate:0.##} fps"));
                    var scalingTip = dpi is null ? "" : Text($"推荐 Windows 缩放 {dpi}%", $"Recommended Windows scaling: {dpi}%");
                    var actualTip = native.Width > 0 && native.Height > 0
                        ? Text($"显示器原生 {native.Width} × {native.Height} @ {native.Rate:0.##} Hz", $"Panel native: {native.Width} × {native.Height} @ {native.Rate:0.##} Hz")
                        : Text("未读取原生分辨率", "Native resolution unavailable");
                    var outputTooltip = string.Join("\n", new[] { actualTip, streamTip, scalingTip }.Where(t => t.Length > 0));
                    var displayTooltip = display.SharedEdid
                        ? Text("此 EDID 由多台显示器共用，按接收端接口区分。", "Multiple displays share this EDID. The receiver uses the port to distinguish them.")
                        : actualTip;

                    string statusText;
                    Color statusColor;
                    if (needsRepair)
                    {
                        statusText = Text("需重新配对", "Re-pair needed");
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if (offline)
                    {
                        statusText = isChecked ? Text("离线 · 跳过", "Offline · Skip") : Text("离线", "Offline");
                        statusColor = ScreenBridgeTheme.Muted;
                    }
                    else if (busy && !isOccupied)
                    {
                        statusText = Text("使用中", "In use");
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if (isOccupied)
                    {
                        statusText = Text("其他主机使用中", "In use by another PC");
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if(status?.Config?.Rotating==display.Connector)
                    {
                        statusText=Text("正在调整方向","Rotating");
                        statusColor=ScreenBridgeTheme.Muted;
                    }
                    else if (display.LinkBad)
                    {
                        statusText = Text("链路恢复中", "Recovering link");
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if (castOnDisplay is not null)
                    {
                        statusText = castOnDisplay.Protocol == "airplay" ? Text("AirPlay 投屏中", "AirPlay casting") : Text("DLNA 投屏中", "DLNA casting");
                        statusColor = ScreenBridgeTheme.Accent;
                    }
                    else if (outputErr is not null)
                    {
                        statusText = outputErr;
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if (blocked)
                    {
                        statusText = Text("暂不可播放", "Playback unavailable");
                        statusColor = ScreenBridgeTheme.Warning;
                    }
                    else if (status?.HostDisplay == "off" && (remote?.StreamProfile is not null || regions.Length > 0 && ctrl.Requested))
                    {
                        statusText = Text("随 Windows 待机", "Windows display off");
                        statusColor = ScreenBridgeTheme.Muted;
                    }
                    else if (regions.Length > 0 && running)
                    {
                        statusText = streamingRegions==0?Text($"等待画面 0/{regions.Length} 区",$"Waiting 0/{regions.Length}"):Text($"已连接 {streamingRegions}/{regions.Length} 区", $"{streamingRegions}/{regions.Length} regions connected");
                        statusColor = streamingRegions == regions.Length ? ScreenBridgeTheme.Accent : ScreenBridgeTheme.Muted;
                    }
                    else if (remote?.State is { } st and not "paused")
                    {
                        statusText = State(st);
                        statusColor = st == "streaming" ? ScreenBridgeTheme.Accent : ScreenBridgeTheme.Muted;
                    }
                    else if (pendingAdd && AnyReceiverActive())
                    {
                        statusText = Text("待连接 · 新增", "Ready · New");
                        statusColor = ScreenBridgeTheme.Accent;
                    }
                    else
                    {
                        statusText = Text("待连接", "Ready");
                        statusColor = ScreenBridgeTheme.Muted;
                    }

                    rows.Add(new UnifiedDisplayRow(
                        Address: address,
                        Fingerprint: client.Fingerprint,
                        PlatformTag: platform,
                        Selection: sel,
                        Display: display,
                        RowKey: $"{address}|{display.Connector}|{display.EdidSha256}"+(display.RegionId is null?"":"|"+display.RegionId),
                        DisplayLabel: DisplayLabelFor(display,status),
                        OutputText: outputText,
                        OutputTooltip: outputTooltip,
                        DisplayTooltip: displayTooltip,
                        StatusText: statusText,
                        StatusColor: statusColor,
                        ActionText: needsRepair ? Text("重新配对", "Re-pair") : display.RegionId!=null&&canCheck&&online ? (ctrl.HasRoute(display.Connector)?Text("释放","Release"):Text("连接","Connect")):Text("详情", "Details"),
                        ActionKind: needsRepair ? "repair" : display.RegionId!=null&&canCheck&&online ? (ctrl.HasRoute(display.Connector)?"region-release":"region-connect"):"details",
                        Checked: isChecked,
                        Checkable: canCheck,
                        Online: online,
                        Running: running && (remote?.State=="streaming" || streamingRegions>0),
                        NeedsRepair: needsRepair,
                        Busy: busy || isOccupied,
                        PlaybackBlocked: blocked,
                        CastActive: castOnDisplay is not null,
                        PendingAdd: pendingAdd,
                        ErrorText: outputErr,ScalingHint: scalingTip));
                }
            }
            else
            {
                // Receiver has no display inventory yet (offline, needs re-pair, reading, or legacy single-display)
                var hasSavedSel = selected.Length > 0;
                var displayLabel = status?.Display.Connector is { Length: > 0 } legacyConn
                    ? legacyConn
                    : hasSavedSel ? string.Join(", ", selected.Select(s => s.Connector)) : "—";
                var outputText = status?.Display.Current is { Width: > 0, Height: > 0 } m
                    ? $"{m.Width} × {m.Height}\n{m.Rate:0.##} Hz"
                    : "—";
                string statusText;
                Color statusColor;
                if (needsRepair)
                {
                    statusText = Text("需重新配对", "Re-pair needed");
                    statusColor = ScreenBridgeTheme.Warning;
                }
                else if (offline)
                {
                    statusText = hasSavedSel ? Text("离线 · 跳过", "Offline · Skip") : Text("离线", "Offline");
                    statusColor = ScreenBridgeTheme.Muted;
                }
                else if (status is null)
                {
                    statusText = Text("正在读取…", "Reading…");
                    statusColor = ScreenBridgeTheme.Muted;
                }
                else if (busy)
                {
                    statusText = Text("使用中", "In use");
                    statusColor = ScreenBridgeTheme.Warning;
                }
                else if (blocked)
                {
                    statusText = Text("暂不可播放", "Playback unavailable");
                    statusColor = ScreenBridgeTheme.Warning;
                }
                else
                {
                    statusText = Text("无可用显示器", "No displays");
                    statusColor = ScreenBridgeTheme.Muted;
                }

                var legacyRunning = _desiredConnection && _client?.Address.ToString() == address;
                rows.Add(new UnifiedDisplayRow(
                    Address: address,
                    Fingerprint: client.Fingerprint,
                    PlatformTag: platform,
                    Selection: null,
                    Display: null,
                    RowKey: $"{address}|__placeholder__",
                    DisplayLabel: displayLabel,
                    OutputText: outputText,
                    OutputTooltip: statusText,
                    DisplayTooltip: statusText,
                    StatusText: statusText,
                    StatusColor: statusColor,
                    ActionText: needsRepair ? Text("重新配对", "Re-pair") : Text("刷新", "Refresh"),
                    ActionKind: needsRepair ? "repair" : "refresh",
                    Checked: hasSavedSel && !needsRepair,
                    Checkable: offline && hasSavedSel,
                    Online: online,
                    Running: legacyRunning || ctrl.Requested,
                    NeedsRepair: needsRepair,
                    Busy: busy,
                    PlaybackBlocked: blocked,
                    CastActive: false,
                    PendingAdd: false,
                    ErrorText: connectErr));
            }
        }
        return rows;
    }

    static string DisplayLabelFor(DisplayInfo display,BoxStatus? status)
    {
        if(display.Parent is null)return display.Number>0?$"{display.Number} · {display.Connector}":display.Connector;
        if(status!=null)return RegionLabel(display,status);
        var name=Text($"分区 {display.Number}",$"Region {display.Number}");
        return $"{display.Parent} · {name}";
    }

    bool AnyReceiverActive() =>
        _desiredConnection || _outputControllers.Values.Any(c => c.Requested);

    bool AnyReceiverAutoWaiting() =>
        _resumePending.Count > 0;

    bool AnyReceiverHasErrors() =>
        _unifiedConnectErrors.Count > 0 || _outputControllers.Values.Any(c => c.Requested && c.Errors.Count > 0);

    bool AnyReceiverNeedsSelectionApply(Dictionary<string, ReceiverPreferences>? prefCache = null)
    {
        foreach (var (address, client) in _pairedReceivers)
        {
            var ctrl = _outputControllers[address];
            var pref = SafeReadPreferences(client, prefCache);
            var draft = _drafts.GetValueOrDefault(client.Fingerprint);
            var desired = draft ?? pref.Selected ?? [];
            var status = _inventories.GetValueOrDefault(address);
            var info = _receiverInfo.GetValueOrDefault(address);
            var online = status is not null && !_offlineReceivers.Contains(address) && !_repairReasons.ContainsKey(address) &&
                status.Usage != "busy" && status.PlaybackSupported != false && (info?.OutputStreaming ?? true);

            if (ctrl.Requested)
            {
                if (!ctrl.HasSelection(desired) || online && status is not null && !(pref with { Selected=desired }).MatchesAppliedSplit(status)) return true;
            }
            else if (online && status is not null)
            {
                var eligible = (pref with { Selected = desired }).Eligible(status);
                if (eligible.Length > 0 && AnyReceiverActive()) return true;
            }
        }
        return false;
    }

    void BuildUnifiedFilterBar(RoundedCard displaysCard, FlowLayoutPanel batchActions)
    {
        _displayFilterBar = new WrappingFlowPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        void SetupChip(RoundedButton chip, DisplayFilterMode mode)
        {
            chip.Margin = new Padding(0, 2, 6, 4);
            chip.Padding = new Padding(10, 3, 10, 3);
            chip.MinimumSize = new Size(0, ScaleWidth(28));
            chip.Click += (_, _) =>
            {
                _displayFilter = mode;
                UpdateOutputList();
            };
        }
        SetupChip(_filterAllChip, DisplayFilterMode.All);
        SetupChip(_filterConnectedChip, DisplayFilterMode.Connected);
        SetupChip(_filterAvailableChip, DisplayFilterMode.Available);
        SetupChip(_filterAttentionChip, DisplayFilterMode.Attention);

        void SetupBatchBtn(RoundedButton btn, string zh, string en, Action handler)
        {
            Bind(btn, zh, en);
            btn.Margin = new Padding(6, 0, 0, 0);
            btn.Padding = new Padding(10, 3, 10, 3);
            btn.MinimumSize = new Size(0, ScaleWidth(28));
            btn.Click += (_, _) => { if (!_userBusy && _connectCancellation is null) handler(); };
        }
        SetupBatchBtn(_selectAvailableButton, "全选可用", "Select available", SelectAllAvailableDisplays);
        SetupBatchBtn(_clearSelectionButton, "清空勾选", "Clear selection", ClearSelectedDisplays);
        batchActions.Controls.AddRange([_selectAvailableButton, _clearSelectionButton]);

        _displayFilterBar.Controls.AddRange([
            _filterAllChip, _filterConnectedChip, _filterAvailableChip, _filterAttentionChip
        ]);
        displaysCard.Controls.Add(_displayFilterBar);
    }

    void SelectAllAvailableDisplays()
    {
        var prefCache = SnapshotPreferences();
        var allRows = CollectUnifiedRows(_receiverFilter, prefCache);
        var byAddress = allRows.GroupBy(r => r.Address, StringComparer.Ordinal);
        foreach (var group in byAddress)
        {
            if (!_pairedReceivers.TryGetValue(group.Key, out var client)) continue;
            // Preserve all existing selections untouched on offline or re-pair-needed receivers.
            if (_offlineReceivers.Contains(group.Key) || _repairReasons.ContainsKey(group.Key) || !_inventories.TryGetValue(group.Key, out var status))
                continue;
            var saved = SafeReadPreferences(client, prefCache);
            var existing = _drafts.GetValueOrDefault(client.Fingerprint) ?? saved.Selected ?? [];
            var seen = status.SelectableDisplays;
            // Preserve unplugged selections on online receivers, add all online available checkable displays
            var preserved = existing.Where(s => s.Resolve(seen) is null);
            var available = group
                .Where(r => r.Online && r.Checkable && r.Selection is not null)
                .Select(r => r.Selection!)
                .Distinct();
            var next = preserved.Concat(available).Distinct().ToArray();
            if (saved.Selected is not null && next.ToHashSet().SetEquals(saved.Selected))
                _drafts.Remove(client.Fingerprint);
            else
                _drafts[client.Fingerprint] = next;
        }
        UpdateOutputList();
    }

    void ClearSelectedDisplays()
    {
        var addresses = _receiverFilter is not null
            ? [_receiverFilter]
            : _pairedReceivers.Keys.ToArray();
        foreach (var address in addresses)
        {
            if (!_pairedReceivers.TryGetValue(address, out var client)) continue;
            var saved = SafeReadPreferences(client);
            OutputSelection[] next = [];
            if (saved.Selected is not null && saved.Selected.Length == 0)
                _drafts.Remove(client.Fingerprint);
            else
                _drafts[client.Fingerprint] = next;
        }
        UpdateOutputList();
    }

    void OnUnifiedGridCheckboxChanged(int rowIndex)
    {
        if (_renderingOutputs || rowIndex < 0 || rowIndex >= _outputList.Rows.Count) return;
        if (_outputList.Rows[rowIndex].Tag is not UnifiedRowTag tag) return;
        SetUnifiedRowChecked(tag, _outputList.Rows[rowIndex].Cells[0].Value is true);
    }

    void SetUnifiedRowChecked(UnifiedRowTag tag, bool checkedNow,bool refresh=true)
    {
        if (!tag.Checkable || !_pairedReceivers.TryGetValue(tag.Address, out var client))
        {
            UpdateOutputList();
            return;
        }
        var saved = SafeReadPreferences(client);
        var current = (_drafts.GetValueOrDefault(client.Fingerprint) ?? saved.Selected ?? []).ToList();

        if (tag.Selection is not null)
        {
            var status = _inventories.GetValueOrDefault(tag.Address);
            var seen = status?.SelectableDisplays ?? [];
            var target=tag.Selection.Resolve(seen);
            current.RemoveAll(s => s == tag.Selection || (target?.Parent is not null && (s.Connector==target.Parent || s.Connector==target.Connector)) ||
                (seen.Length > 0 && s.Resolve(seen)?.Connector == tag.Selection.Connector));
            if (checkedNow) current.Add(tag.Selection);
        }
        else if (!checkedNow)
        {
            // Unchecking an offline placeholder clears saved selections for that receiver.
            current.Clear();
        }

        var next = current.Distinct().ToArray();
        if (saved.Selected is not null && next.ToHashSet().SetEquals(saved.Selected))
            _drafts.Remove(client.Fingerprint);
        else
            _drafts[client.Fingerprint] = next;
        if(refresh)UpdateOutputList();
    }

    async Task HandleUnifiedRowAction(object? rawTag)
    {
        try
        {
            if (rawTag is not UnifiedRowTag tag) return;
            if (tag.ActionKind == "repair")
            {
                if (!_userBusy && _connectCancellation is null)
                    await Act(() => ShowAddReceiver(tag.Address), userAction: true);
                return;
            }
            if (tag.ActionKind == "refresh")
            {
                if (!_userBusy && _connectCancellation is null)
                    await Act(() => RefreshSingleReceiverAsync(tag.Address, CancellationToken.None), userAction: true);
                return;
            }
            if (tag.Selection is not null)
            {
                if (_expandedRowAddress == tag.Address && _expandedDisplay == tag.Selection)
                {
                    _expandedDisplay = null;
                    _expandedRowAddress = null;
                }
                else
                {
                    _expandedRowAddress = tag.Address;
                    _expandedDisplay = tag.Selection;
                }
                _lastExpandedDisplay = null;
                UpdateDisplayDetails();
            }
        }
        catch (Exception ex)
        {
            _actionMessage = () => ex.Message;
            if (!IsDisposed) _actionStatus.Text = ex.Message;
        }
    }

    void ApplyUnifiedPreferenceToggle(Func<ReceiverPreferences, ReceiverPreferences> change, bool updateStartup)
    {
        // Sync preference across all receivers that currently have checked displays (or all paired receivers if none checked).
        var targets = new List<BoxClient>();
        foreach (var (_, client) in _pairedReceivers)
        {
            var pref = SafeReadPreferences(client);
            var sel = _drafts.GetValueOrDefault(client.Fingerprint) ?? pref.Selected ?? [];
            if (sel.Length > 0) targets.Add(client);
        }
        if (targets.Count == 0) return;

        foreach (var client in targets)
        {
            try
            {
                if (!TryReadPreferences(client, out var current))
                {
                    SetStatus(() => Text("无法读取接收端设置，未覆盖原配置。", "Could not read receiver preferences; existing settings were kept."));
                    continue;
                }
                _preferences.Save(client, change(current));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                SetStatus(() => Text("无法保存接收端设置。", "Could not save receiver preferences."));
            }
        }
        if (updateStartup) SyncStartup();
        UpdateOutputList();
    }

    void SaveAllDrafts()
    {
        if (_drafts.Count == 0) return;
        var savedAny = false;
        foreach (var (fingerprint, selected) in _drafts.ToArray())
        {
            var client = _pairedReceivers.Values.FirstOrDefault(c => StringComparer.OrdinalIgnoreCase.Equals(c.Fingerprint, fingerprint));
            if (client is null) { _drafts.Remove(fingerprint); continue; }
            try
            {
                if (!TryReadPreferences(client, out var pref))
                {
                    SetStatus(() => Text("无法读取原配置，默认方案暂未保存。", "Could not read existing preferences; default plan was not overwritten."));
                    continue;
                }
                _preferences.Save(client, pref with { Selected = selected });
                var address=client.Address.ToString();
                _temporaryRegions.GetValueOrDefault(address)?.RemoveWhere(item=>selected.Contains(item));
                _releasedRegions.GetValueOrDefault(address)?.RemoveWhere(id=>selected.All(item=>item.RegionId!=id));
                _drafts.Remove(fingerprint);
                savedAny = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                SetStatus(() => Text("无法保存默认方案。", "Could not save default plan."));
            }
        }
        if (_drafts.Count>0)throw new InvalidOperationException(Text($"仍有 {_drafts.Count} 台设备未保存。请检查配置后重试。",$"Unsaved changes on {_drafts.Count} receiver(s). Check settings and retry."));
        if (savedAny)
        {
            SetStatus(() => Text("已保存全部接收端的默认方案。", "Saved default plan for all receivers."));
            UpdateOutputList();
        }
    }

    async Task RefreshSingleReceiverAsync(string address, CancellationToken cancellation)
    {
        if (!_pairedReceivers.TryGetValue(address, out var client)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        _lastReceiverProbe[address] = Environment.TickCount64;
        try
        {
            var status = await ReadInventory(client, deadline.Token);
            if (_client == client)
            {
                _box = status;
                _outputCapability = _receiverInfo.TryGetValue(address, out var info) && info.OutputStreaming;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException) { }
        _screen = WindowsDisplay.Find();
        UpdateProfiles();
        UpdateOutputList();
        UpdateHostStatus();
        UpdatePowerOptions();
    }

    async Task RefreshAllReceiversAsync(CancellationToken cancellation = default, bool respectOfflineBackoff = false)
    {
        if (_pairedReceivers.Count == 0)
        {
            UpdateOutputList();
            return;
        }
        var now = Environment.TickCount64;
        var targets = _pairedReceivers.ToArray();
        await Task.WhenAll(targets.Select(async pair =>
        {
            var (address, client) = pair;
            if (respectOfflineBackoff && (_offlineReceivers.Contains(address) || _repairReasons.ContainsKey(address)) &&
                now - _lastReceiverProbe.GetValueOrDefault(address) < 8_000)
                return;
            _lastReceiverProbe[address] = now;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var status = await ReadInventory(client, deadline.Token);
                if (_client == client)
                {
                    _box = status;
                    _outputCapability = _receiverInfo.TryGetValue(address, out var info) && info.OutputStreaming;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException) { }
        }));
        cancellation.ThrowIfCancellationRequested();
        _screen = WindowsDisplay.Find();
        UpdateProfiles();
        UpdateOutputList();
        UpdateHostStatus();
        UpdatePowerOptions();
    }

    async Task DisconnectSingleReceiverAsync(string address)
    {
        if (!_pairedReceivers.TryGetValue(address, out var client)) return;
        var ctrl = _outputControllers[address];
        var isLegacy = _client == client && _desiredConnection;
        _temporaryRegions.Remove(address);
        _releasedRegions.Remove(address);
        if (isLegacy) _desiredConnection = false;
        _resumePending.Remove(address);
        _powerDelivery.Forget(address);
        _unifiedConnectErrors.Remove(address);
        if (TryReadPreferences(client, out var pref))
        {
            try { _preferences.Save(client, pref with { ResumeRequested = false }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (client.HasLease || _receiverInfo.GetValueOrDefault(address)?.ExclusiveSession != true)
                await client.Stop(deadline.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException) { }
        finally
        {
            if (isLegacy && _desiredVideoPort != 0) await _capture.StopAsync();
            if (isLegacy) ReleaseLegacyDisplay();
            await ctrl.StopAsync();
            await ReleaseReceiverLease(client);
            if (_inventories.TryGetValue(address, out var inv))
            {
                var otherOccupied = (inv.Outputs ?? [])
                    .Where(o => o.Occupied || StringComparer.Ordinal.Equals(o.State, "in_use"))
                    .ToArray();
                var cleared = inv with { Outputs = otherOccupied, StreamProfile = null };
                _inventories[address] = cleared;
                if (_client == client) _box = cleared;
            }
        }
    }

    async Task DisconnectSingleReceiverAndRefreshAsync(string address)
    {
        await DisconnectSingleReceiverAsync(address);
        if (AnyReceiverActive())
        {
            try { await ApplyUnifiedTopologyAsync(null, [], CancellationToken.None); }
            catch (InvalidOperationException) { }
        }
        SyncStartup();
        UpdateOutputList();
        RefreshDisplayLayoutPageIfClean();
        SetStatus(() => Text($"已断开 {address}，默认方案已保留。", $"Disconnected {address}. Default plan kept."));
    }

    void TrackSavedVirtualDisplays()
    {
        if (!Directory.Exists(_settingsFolder)) return;
        foreach (var file in Directory.EnumerateFiles(_settingsFolder,"outputs-*.json"))
        {
            var id=Path.GetFileNameWithoutExtension(file)["outputs-".Length..];
            _reservations.TrackPreviousBindings(MultiDisplay.ReadSavedBindings(_settingsFolder,id));
        }
    }

    async Task DisconnectAllAsync()
    {
        using var cleanup = _reservations.DeferCleanup();
        TrackSavedVirtualDisplays();
        var activeAddresses = _pairedReceivers.Keys
            .Where(addr => _outputControllers[addr].Requested || _resumePending.Contains(addr) || (_desiredConnection && _client?.Address.ToString() == addr))
            .ToArray();
        if (activeAddresses.Length == 0)
        {
            if (_client is not null) await Pause();
            return;
        }
        await Task.WhenAll(activeAddresses.Select(DisconnectSingleReceiverAsync));
        SyncStartup();
        UpdateOutputList();
        RefreshDisplayLayoutPageIfClean();
        SetStatus(() => Text("已断开全部扩展连接，默认方案已保留。", "Disconnected all extended displays. Default plan kept."));
    }

    async Task ApplyUnifiedPlanAsync(CancellationToken cancellation,bool useDrafts=true)
    {
        // Legacy single-display or mirror mode on a single focused receiver keeps the existing single-receiver path.
        if (IsSingleLegacyOrMirrorMode())
        {
            await Connect(cancellation, useDraft: useDrafts);
            return;
        }

        using var planCleanup = _reservations.DeferCleanup();
        if (_legacyDisplay is null) TrackSavedVirtualDisplays();
        if(useDrafts)SaveAllDrafts();
        _unifiedConnectErrors.Clear();
        SetStatus(() => Text("正在检查所有已选接收端和显示器…", "Checking selected receivers and displays…"));

        // Ensure fresh inventory for receivers that have selections or active sessions.
        var toProbe = _pairedReceivers.Keys.Where(addr =>
        {
            var client = _pairedReceivers[addr];
            var pref = SafeReadPreferences(client);
            return _outputControllers[addr].Requested || (pref.Selected is { Length: > 0 });
        }).ToArray();

        await Task.WhenAll(toProbe.Select(async addr =>
        {
            var client = _pairedReceivers[addr];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var status = await ReadInventory(client, deadline.Token);
                if (_client == client) _box = status;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException) { }
        }));
        cancellation.ThrowIfCancellationRequested();

        var toStop = new List<string>();
        var toRun = new List<(string Address, BoxClient Client, BoxStatus Status, BoxInfo Info, ReceiverPreferences Prefs, DisplayInfo[] Eligible, bool NeedsWork)>();
        var skippedOfflineDisplays = 0;

        foreach (var address in _pairedReceivers.Keys.Order(StringComparer.Ordinal))
        {
            var client = _pairedReceivers[address];
            var ctrl = _outputControllers[address];
            var prefs = SafeReadPreferences(client);
            // Explicit user Apply/Connect plan clears temporary region releases on targeted receivers.
            _releasedRegions.Remove(address);
            if(useDrafts && _desktopSession && _temporaryRegions.ContainsKey(address))
                prefs=prefs with {Selected=SessionSelection(address,prefs.Selected??[])};
            var selected = prefs.Selected ?? [];
            var status = _inventories.GetValueOrDefault(address);
            var info = _receiverInfo.GetValueOrDefault(address);
            var needsRepair = _repairReasons.ContainsKey(address);
            var offline = !needsRepair && _offlineReceivers.Contains(address);

            if (needsRepair || offline || status is null)
            {
                if (selected.Length > 0) skippedOfflineDisplays += selected.Length;
                if (ctrl.Requested && selected.Length == 0) toStop.Add(address);
                continue;
            }
            if (status.Usage == "busy")
            {
                if (selected.Length > 0) _unifiedConnectErrors[address] = Error("RECEIVER_IN_USE");
                continue;
            }
            if (status.PlaybackSupported == false)
            {
                if (selected.Length > 0) _unifiedConnectErrors[address] = PlaybackExplanation(status);
                continue;
            }
            if (info is null || !info.OutputStreaming)
            {
                if (ctrl.Requested && selected.Length == 0) toStop.Add(address);
                continue;
            }

            var eligible = prefs.Eligible(status);
            if(status.UsesPublishedLayout && status.Config is {RegionCapacity:>0} capacity && eligible.Length>capacity.RegionCapacity)
            {
                _unifiedConnectErrors[address]=Text($"最多同时连接 {capacity.RegionCapacity} 路，请减少勾选。",$"Select at most {capacity.RegionCapacity} concurrent streams.");
                continue;
            }
            if (eligible.Length == 0)
            {
                if (ctrl.Requested) toStop.Add(address);
                continue;
            }

            var alreadyHealthy = ctrl.Requested && ctrl.HasSelection(selected) && ctrl.Errors.Count == 0 &&
                prefs.MatchesAppliedSplit(status) &&
                eligible.All(d => status.Outputs?.Any(o => o.Connector == d.Connector && o.State is "starting" or "rendering_unverified" or "streaming") == true);
            var effective=prefs;
            if(status.UsesPublishedLayout || selected.Any(item=>item.RegionId!=null))
            {
                effective=prefs with {Selected=eligible.Select(OutputSelection.From).ToArray(),UseSplit=false,ActiveSplitPlan=null};
                skippedOfflineDisplays+=Math.Max(0,selected.Length-eligible.Length);
            }
            toRun.Add((address, client, status, info, effective, eligible, !alreadyHealthy));
        }

        // 1. Stop unchecked receivers first to immediately release their virtual displays.
        if (toStop.Count > 0)
        {
            await Task.WhenAll(toStop.Select(DisconnectSingleReceiverAsync));
        }

        if (toRun.Count == 0)
        {
            SyncStartup();
            UpdateOutputList();
            RefreshDisplayLayoutPageIfClean();
            if (_unifiedConnectErrors.Count > 0)
                throw new InvalidOperationException(string.Join("；", _unifiedConnectErrors.Select(kv => $"{kv.Key}: {kv.Value}")));
            if (skippedOfflineDisplays > 0)
                SetStatus(() => Text($"已选的 {skippedOfflineDisplays} 块显示器当前离线，上线后可自动恢复。", $"{skippedOfflineDisplays} selected display(s) are currently offline."));
            else if (toStop.Count > 0)
                SetStatus(() => Text("已更新连接状态。", "Connection updated."));
            else
                throw new InvalidOperationException(Text("请至少勾选一块在线可用的显示器。", "Select at least one online available display."));
            return;
        }

        var reservationsBefore=new Dictionary<BoxClient,(bool Held,string[] Claims)>();
        var completed=new HashSet<BoxClient>();
        var existingVirtuals = WindowsDisplay.FindVirtualDisplays(false).Select(d => d.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
        foreach(var item in toRun.Where(target=>target.NeedsWork && target.Eligible.Any(display=>display.RegionId!=null)).ToArray())
        {
            reservationsBefore[item.Client]=(item.Client.HasLease,item.Client.CurrentClaims());
            try
            {
                await item.Client.AcquireLease(cancellation,shared:true);
                await item.Client.ClaimRegions(item.Status,item.Eligible,cancellation);
            }
            catch(Exception error)when(!cancellation.IsCancellationRequested && error is (InvalidOperationException or IOException or HttpRequestException or OperationCanceledException))
            {
                _unifiedConnectErrors[item.Address]=error.Message;
                toRun.Remove(item);
            }
        }
        if(toRun.Count==0)throw new InvalidOperationException(string.Join("\n",_unifiedConnectErrors.Values));

        // 2. Single unified virtual display + custom exact mode pre-allocation across all target receivers!
        var totalNeeded = toRun.Sum(item => item.Eligible.Length);
        var preferredPaths = toRun
            .SelectMany(item => MultiDisplay.ReadSavedBindings(_settingsFolder, item.Status.DeviceId))
            .Select(b => b.MonitorPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (SetupPayload.Bundled) await _setup.EnsureCapture();
        cancellation.ThrowIfCancellationRequested();
        await WindowsDisplay.EnsurePhysicalPrimary();
        var desiredExactModes = ExactVirtualModes(toRun
            .Where(item => item.Info.ExactOutputModes || item.Eligible.Any(output => output.RegionId != null))
            .SelectMany(item => item.Eligible));

        if (WindowsDisplay.FindVirtualDisplays().Count < totalNeeded)
        {
            SetStatus(() => Text($"正在统一分配 {totalNeeded} 块虚拟屏…", $"Allocating {totalNeeded} virtual displays…"));
            if (!WindowsDisplay.HasInstalledDriver()) await _setup.Prepare(extend: false, installDriver: true, cancellation: cancellation);
            cancellation.ThrowIfCancellationRequested();
            await ConfigureVirtualDisplays(totalNeeded, cancellation, preferredPaths, desiredExactModes);
        }
        _reservations.TrackEnabled(existingVirtuals);

        // Pre-check exact custom resolutions across ALL target receivers in one single driver call.
        if (desiredExactModes.Length > 0)
        {
            var modeSets = WindowsDisplay.FindVirtualDisplays().Select(WindowsDisplay.Modes).ToArray();
            var missing = desiredExactModes.Where(mode => !modeSets.Any(modes =>
                modes.Any(candidate => Profiles.Supports(candidate, new Profile(mode.Width, mode.Height, (int)Math.Round(mode.Rate), 0))))).ToArray();
            if (missing.Length > 0)
            {
                SetStatus(() => Text("正在为所选显示器统一准备分辨率，虚拟屏会短暂重连…", "Preparing resolutions for selected displays. Virtual displays will reconnect briefly…"));
                await DriverSetup.RequestVirtualDisplays(totalNeeded, missing, cancellation: cancellation);
                cancellation.ThrowIfCancellationRequested();
                var deadline = Stopwatch.StartNew();
                do
                {
                    WindowsDisplay.TryEnableVirtualDisplays(totalNeeded, preferredPaths);
                    if (WindowsDisplay.FindVirtualDisplays().Count >= totalNeeded) break;
                    await Task.Delay(400, cancellation);
                } while (deadline.Elapsed < TimeSpan.FromSeconds(12));
            }
        }

        // 3. Connect target receivers with bounded concurrency (2 receivers in parallel) after upfront
        // parallel probe + single unified virtual-display/mode allocation, keeping _reservations.Trim() deferred
        // until all target receivers finish so concurrent routes never reclaim each other's displays.
        var toConnect = toRun.Where(item => item.NeedsWork).ToArray();
        if (toConnect.Length > 0)
        {
            SetStatus(() => Text($"正在连接 {toConnect.Length} 台接收端（共 {toRun.Sum(i => i.Eligible.Length)} 块显示器）…",
                $"Connecting {toConnect.Length} receiver(s) ({toRun.Sum(i => i.Eligible.Length)} displays)…"));

            using var bounded = new SemaphoreSlim(2, 2);
            try
            {
                // SetDisplayConfig activates these paths temporarily. Keep them in each
                // layout commit until all receivers have finished claiming their outputs.
                _batchVirtualPaths=WindowsDisplay.FindVirtualDisplays(useCache:false)
                    .Select(display=>display.MonitorId).OfType<string>()
                    .Where(path=>!existingVirtuals.Contains(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await Task.WhenAll(toConnect.Select(async item =>
                {
                    await bounded.WaitAsync(cancellation);
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        await WithReceiverLease(item.Client, item.Info, cancellation, async () =>
                        {
                            await ConnectOutputs(item.Client, item.Status, item.Prefs, item.Info.ExactOutputModes, allowElevation: true, cancellation, skipTrim: true);
                        });
                        completed.Add(item.Client);
                        if(!useDrafts){_releasedRegions.Remove(item.Address);_temporaryRegions.Remove(item.Address);}
                        if (TryReadPreferences(item.Client, out var latestPrefs))
                            _preferences.Save(item.Client, latestPrefs with { ResumeRequested = true });
                        _resumePending.Remove(item.Address);
                        _unifiedConnectErrors.Remove(item.Address);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException or BoxRequestException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        _unifiedConnectErrors[item.Address] = error.Message;
                    }
                    finally
                    {
                        bounded.Release();
                    }
                }));
            }
            finally
            {
                _batchVirtualPaths=null;
            }
            cancellation.ThrowIfCancellationRequested();
        }

        // Only now are all concurrently started displays registered, with no provisional paths.
        if (toStop.Count > 0 && toConnect.Length == 0 && toRun.Count > 0 ||
            toConnect.Length>0 && (toRun.Count>1 || toStop.Count>0 || toRun.Any(item=>item.Eligible.Length>1)) &&
            _layoutStore.AutoRestore && !_windowsPower.Locked && completed.Count>0)
        {
            try { await ApplyUnifiedTopologyAsync(null, [], cancellation); }
            catch (InvalidOperationException) { }
        }

        if (_desiredConnection)
        {
            _desiredConnection = false;
            if (_desiredVideoPort != 0) _capture.Stop();
            ReleaseLegacyDisplay();
            if (_client is { } legacyClient && !toStop.Contains(legacyClient.Address.ToString(), StringComparer.Ordinal))
            {
                try
                {
                    using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await legacyClient.Stop(stopDeadline.Token);
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException) { }
            }
        }
        SyncStartup();
        await RefreshAllReceiversAsync(CancellationToken.None);
        RefreshDisplayLayoutPageIfClean();

        var connectedDisplays = toRun.Sum(item=>item.Eligible.Count(display=>_inventories.GetValueOrDefault(item.Address)?.Outputs?.Any(output=>output.Connector==display.Connector && !output.Occupied && output.State=="streaming" && string.IsNullOrEmpty(output.LastError))==true));
        if (_unifiedConnectErrors.Count > 0)
        {
            var errSummary = string.Join("；", _unifiedConnectErrors.Select(kv => $"{kv.Key}: {kv.Value}"));
            SetStatus(() => Text($"已连接 {connectedDisplays} 块显示器，部分接收端失败：{errSummary}",
                $"Connected {connectedDisplays} display(s); some receivers failed: {errSummary}"));
        }
        else if (skippedOfflineDisplays > 0)
        {
            SetStatus(() => Text($"已确认 {connectedDisplays} 路，跳过 {skippedOfflineDisplays} 个离线、占用或失效的目标。",
                $"Confirmed {connectedDisplays} streams. Skipped {skippedOfflineDisplays} offline, occupied or unavailable targets."));
        }
        else
        {
            var requested=toRun.Sum(item=>item.Eligible.Length);
            SetStatus(() => connectedDisplays==requested?Text($"已连接 {connectedDisplays} 路。",$"Connected {connectedDisplays} streams."):
                Text($"已提交 {requested} 路，首帧确认进度见各屏状态。",$"Requested {requested} streams. See each display for first-frame confirmation."));
        }
        }
        finally
        {
            _reservations.TrackEnabled(existingVirtuals);
            foreach(var (client,prior) in reservationsBefore.Where(item=>!completed.Contains(item.Key)))
            {
                if(!prior.Held){await ReleaseReceiverLease(client);continue;}
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try {await client.ReleaseUnusedRegions(prior.Claims,cleanup.Token);}
                catch(Exception error)when(error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException){}
            }
        }
    }
}
