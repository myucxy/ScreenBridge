using System.Text.Json;
using System.Text.Json.Nodes;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class MultiDisplay(string settings, SetupPayload setup, DisplayReservations reservations) : IDisposable
{
    static long _topologyEpoch = 1;
    static readonly object _sourcesCacheGate = new();
    static (long Epoch, long Tick, Sources Value)? _cachedSources;
    const long SourcesCacheTtlMs = 30_000;

    internal static long TopologyEpoch => Volatile.Read(ref _topologyEpoch);

    internal static void InvalidateTopologyCache()
    {
        Interlocked.Increment(ref _topologyEpoch);
        lock (_sourcesCacheGate) _cachedSources = null;
        WindowsDisplay.InvalidateDisplayCache();
    }

    readonly Dictionary<string, RunningOutput> _running = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _retryAfter = new(StringComparer.Ordinal);
    bool _requested;
    bool _exactModes;
    ReceiverPreferences _preferences = new();
    long _nextTopologyCheck;
    string? _receiver;
    string? _platform;
    bool _supportsQualityModes;
    int? _hardwareMaxBitrateKbps;
    long _lastResponse;
    int _growthRequested;
    bool _refreshAfterUnlock;
    long _fastRetryUntil;

    sealed record RunningOutput(DisplayLayoutPlan.Route Route, ManagedCapture Capture, WindowsDisplay.Target Target, bool SharedEdid);
    sealed record Sources(Guid Primary, DisplayLayoutPlan.VirtualDisplay[] Virtual, Dictionary<Guid, WindowsDisplay.Target> Targets);

    internal sealed record ActiveOutputInfo(
        string DeviceId,
        string Connector,
        string? EdidSha256,
        bool SharedEdid,
        string? MonitorPath,
        string DeviceName,
        Profile Profile,
        Rectangle Bounds);

    internal sealed record PendingOutputApply(
        string DeviceId,
        string Connector,
        string? EdidSha256,
        bool SharedEdid,
        WindowsDisplay.Target Target,
        Profile Profile);

    internal Func<IReadOnlyList<PendingOutputApply>, CancellationToken, Task<bool>>? OnApplyModesAndLayout { get; set; }

    internal bool Requested => _requested;

    internal sealed record TouchRoute(string Connector, int Port, WindowsDisplay.Target Target);

    internal TouchRoute[] TouchOutputs()
    {
        if (!_requested || _running.Count == 0 || _running.Count > 1 &&
            (_platform != "android" || _running.Keys.Any(connector => !connector.Contains('~')))) return [];
        // Always read fresh uncached Windows display topology for touch injection authorization
        // so stale rectangles can never route synthetic touch onto a physical or primary monitor.
        var live = WindowsDisplay.FindVirtualDisplays(useCache: false);
        var physical = WindowsDisplay.FindPhysicalDisplays(useCache: false);
        var primaryBounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        var routes = new List<TouchRoute>();
        foreach (var output in _running.Values.OrderBy(route => route.Route.Connector, StringComparer.Ordinal))
        {
            if (!output.Capture.Running || string.IsNullOrWhiteSpace(output.Target.MonitorId)) return [];
            var targets = live.Where(item =>
                StringComparer.OrdinalIgnoreCase.Equals(item.MonitorId,output.Target.MonitorId) &&
                StringComparer.OrdinalIgnoreCase.Equals(item.Name,output.Target.Name)).ToArray();
            if (targets.Length != 1) return [];
            var target = targets[0];
            if (target.Bounds.Width < 2 || target.Bounds.Height < 2 ||
                (!primaryBounds.IsEmpty && target.Bounds.IntersectsWith(primaryBounds)) ||
                live.Any(screen => screen != target && screen.Bounds.IntersectsWith(target.Bounds)) ||
                physical.Any(screen => screen.Bounds.IntersectsWith(target.Bounds))) return [];
            routes.Add(new(output.Route.Connector,output.Route.VideoPort,target));
        }
        return [..routes];
    }

    internal IReadOnlyList<ActiveOutputInfo> ActiveOutputs()
    {
        if (_receiver is not { } deviceId || _running.Count == 0) return [];
        var live = WindowsDisplay.FindVirtualDisplays();
        var list = new List<ActiveOutputInfo>(_running.Count);
        foreach (var (connector, output) in _running)
        {
            var target = live.FirstOrDefault(v =>
                (!string.IsNullOrWhiteSpace(output.Target.MonitorId) && StringComparer.OrdinalIgnoreCase.Equals(v.MonitorId, output.Target.MonitorId)) ||
                StringComparer.OrdinalIgnoreCase.Equals(v.Name, output.Target.Name)) ?? output.Target;
            list.Add(new ActiveOutputInfo(
                deviceId,
                connector,
                output.Route.Edid,
                output.SharedEdid,
                target.MonitorId,
                target.Name,
                output.Route.Profile,
                target.Bounds));
        }
        return list;
    }

    internal void RefreshRunningTargetBounds(IReadOnlyList<WindowsDisplay.Target> liveTargets)
    {
        foreach (var (connector, output) in _running.ToArray())
        {
            var matched = liveTargets.FirstOrDefault(v =>
                (!string.IsNullOrWhiteSpace(output.Target.MonitorId) && StringComparer.OrdinalIgnoreCase.Equals(v.MonitorId, output.Target.MonitorId)) ||
                StringComparer.OrdinalIgnoreCase.Equals(v.Name, output.Target.Name));
            if (matched is not null)
                _running[connector] = output with { Target = matched };
        }
    }
    internal void Select(ReceiverPreferences preferences) { _preferences = preferences; _nextTopologyCheck = 0; }
    internal bool HasSelection(OutputSelection[] selected) => _preferences.Selected is { } current&&current.ToHashSet().SetEquals(selected);
    ReceiverPreferences IncludeRunning(ReceiverPreferences preferences,BoxStatus status,int available)
    {
        if(!_requested||_preferences.Selected is not { } current||preferences.Selected is not { } selected)return preferences;
        var displays=status.Displays??[];
        var retained=current.Where(selection=>selection.Resolve(displays) is { } display&&_running.ContainsKey(display.Connector));
        var staged=preferences with {Selected=selected.Concat(retained).Distinct().ToArray()};
        return staged.Eligible(status).Length<=available?staged:preferences;
    }
    internal Mode? ReadWindowsMode(string connector)
    {
        if(!_running.TryGetValue(connector,out var output)||!output.Capture.Running)return null;
        try { return WindowsDisplay.Current(output.Target); }
        catch(InvalidOperationException) { return null; }
    }
    internal IReadOnlyDictionary<string, string> Errors => _errors;
    internal bool AllServiceBacked => _running.Count > 0 && _running.Values.All(output => output.Capture.ServiceBacked);
    internal void ResetUnreachableGrace() { if (_requested) _lastResponse = Environment.TickCount64; }
    internal void ResetLockRecovery(bool refreshStreams = false)
    {
        if (!_requested) return;
        _lastResponse = Environment.TickCount64;
        _nextTopologyCheck = 0;
        _fastRetryUntil = Environment.TickCount64 + 15_000;
        _retryAfter.Clear();
        _errors.Clear();
        if (refreshStreams) _refreshAfterUnlock = true;
    }

    internal static string? BindingsPath(string settings, string? deviceId)
    {
        if (deviceId is not { Length: 32 } || !deviceId.All(Uri.IsHexDigit)) return null;
        return Path.Combine(settings, $"outputs-{deviceId}.json");
    }

    internal static DisplayLayoutPlan.Binding[] ReadSavedBindings(string settings, string? deviceId)
    {
        var path = BindingsPath(settings, deviceId);
        if (path is null || !File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<DisplayLayoutPlan.Binding[]>(File.ReadAllText(path)) ?? []; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    internal static void DeleteSavedBindings(string settings, string? deviceId)
    {
        var path = BindingsPath(settings, deviceId);
        if (path is null) return;
        foreach (var candidate in new[] { path, path + ".pending" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal void RevokeOfflineOutputPairings(string deviceId) => RevokeOfflinePairings(settings, deviceId);

    internal static void RevokeOfflinePairings(string settings, string? deviceId)
    {
        if (deviceId is not { Length: 32 } || !deviceId.All(Uri.IsHexDigit)) return;
        var stateFiles = new List<string>();
        var legacyState = Path.Combine(settings, "capture", "config", "sunshine_state.json");
        if (File.Exists(legacyState)) stateFiles.Add(legacyState);
        var outputs = Path.Combine(settings, "capture-outputs");
        if (Directory.Exists(outputs))
        {
            foreach (var directory in Directory.EnumerateDirectories(outputs))
            {
                var statePath = Path.Combine(directory, "config", "sunshine_state.json");
                if (File.Exists(statePath)) stateFiles.Add(statePath);
            }
        }
        var targetName = $"ScreenBridge {deviceId}";
        var legacyTargetName = $"Wyse {deviceId}";
        foreach (var statePath in stateFiles)
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(statePath)) is not JsonObject doc ||
                    doc["root"]?["named_certs"] is not JsonArray certs) continue;
                var removed = false;
                for (var i = certs.Count - 1; i >= 0; i--)
                {
                    if (certs[i]?["name"] is JsonValue val && val.TryGetValue<string>(out var name) && (name == targetName || name == legacyTargetName))
                    {
                        certs.RemoveAt(i);
                        removed = true;
                    }
                }
                if (!removed) continue;
                var temp = statePath + ".pending";
                try
                {
                    File.WriteAllText(temp, doc.ToJsonString());
                    File.Move(temp, statePath, overwrite: true);
                }
                finally { if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { } }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
    }

    internal string? LatestLogPath()
    {
        var candidates = new List<string>();
        var outputs = Path.Combine(settings, "capture-outputs");
        if (Directory.Exists(outputs))
            candidates.AddRange(Directory.EnumerateDirectories(outputs).Select(dir => Path.Combine(dir, "config", "sunshine.log")));
        foreach (var output in _running.Values)
            if (output.Capture.ServiceBacked) candidates.Add(CaptureService.SlotLogPath(output.Route.VideoPort));
        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    internal string[] CapturePaths()
    {
        var outputs = Path.Combine(settings, "capture-outputs");
        if (!Directory.Exists(outputs)) return [];
        return Directory.EnumerateDirectories(outputs).Select(directory => Path.Combine(directory, "sunshine.exe"))
            .Where(executable => File.Exists(executable)).ToArray();
    }

    internal async Task Connect(BoxClient client, BoxStatus status, ReceiverPreferences preferences, bool exactModes=false,CancellationToken cancellation=default,string? platform=null,bool supportsQualityModes=false,bool deferTrim=false,int? hardwareMaxBitrateKbps=null)
    {
        var sources = await ReadSources(requireFresh: true);
        var outputs = preferences.Eligible(status);
        if (sources.Virtual.Length < outputs.Length)
            throw new InvalidOperationException(Text(
                $"接收端检测到 {outputs.Length} 块显示器，Windows 目前仅有 {sources.Virtual.Length} 块独立虚拟屏。",
                $"The receiver detected {outputs.Length} displays. Windows currently has {sources.Virtual.Length} independent virtual displays."));

        cancellation.ThrowIfCancellationRequested();
        var previousPreferences=_preferences;
        var previousExact=_exactModes;
        var previousRequested=_requested;
        var previousRoutes=_running.ToDictionary(pair=>pair.Key,pair=>pair.Value.Route,StringComparer.Ordinal);
        var previousErrors=_errors.ToArray();
        _requested = true;
        _exactModes = exactModes;
        _receiver = status.DeviceId;
        _platform = platform ?? _platform;
        _supportsQualityModes = supportsQualityModes;
        _hardwareMaxBitrateKbps = hardwareMaxBitrateKbps;
        _lastResponse = Environment.TickCount64;
        var reservedElsewhere=reservations.Required(status.DeviceId,0);
        var staging=IncludeRunning(preferences,status,sources.Virtual.Length-reservedElsewhere);
        Select(staging);
        _retryAfter.Clear();
        try
        {
            await Reconcile(client,status,sources,cancellation,deferTrim);
            cancellation.ThrowIfCancellationRequested();
        }
        catch
        {
            foreach(var (connector,output) in _running.ToArray())
            {
                if(previousRoutes.TryGetValue(connector,out var previous)&&previous==output.Route)continue;
                Drop(connector);
                await StopRemoteOutput(client,connector);
            }
            if(!previousRequested)Stop();
            else
            {
                Select(previousPreferences);
                _exactModes=previousExact;
                _retryAfter.Clear();
                _errors.Clear();
                foreach(var error in previousErrors)_errors[error.Key]=error.Value;
                reservations.Retain(status.DeviceId,_running.Keys.ToHashSet(StringComparer.Ordinal));
            }
            throw;
        }
        Select(preferences);
        var retained=preferences.Eligible(status).Select(display=>display.Connector).ToHashSet(StringComparer.Ordinal);
        foreach(var connector in _running.Keys.Where(connector=>!retained.Contains(connector)).ToArray())
        {
            Drop(connector);
            await StopRemoteOutput(client,connector);
        }
        reservations.Retain(status.DeviceId,retained);
    }

    internal async Task Poll(BoxClient client, BoxStatus status, Func<bool> canResume, Func<int,Task>? grow = null)
    {
        if (!_requested || !canResume() || Environment.TickCount64 < _nextTopologyCheck) return;
        _lastResponse = Environment.TickCount64;
        _nextTopologyCheck = Environment.TickCount64 + 2_000;
        var demand = _preferences.Eligible(status).Length;
        if (demand > 0)
        {
            var existing=WindowsDisplay.FindVirtualDisplays().Select(display=>display.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var required=reservations.Required(status.DeviceId, demand);
            var preferredPaths=ReadSavedBindings(settings,status.DeviceId).Select(binding=>binding.MonitorPath).ToArray();
            var enabledSync = WindowsDisplay.TryEnableVirtualDisplays(required,preferredPaths);
            if (enabledSync)
            {
                if (WindowsDisplay.FindVirtualDisplays().Count != existing.Count)
                    InvalidateTopologyCache();
            }
            else if (grow is not null && _growthRequested != required)
            {
                _growthRequested = required;
                try { await grow(required); }
                catch { _growthRequested = 0; throw; }
                InvalidateTopologyCache();
            }
            reservations.TrackEnabled(existing);
        }
        await Reconcile(client, status, await ReadSources(requireFresh: false), canResume:canResume);
    }

    internal void Unreachable()
    {
        if (_requested && Environment.TickCount64 - _lastResponse >= 15_000) Stop();
    }

    async Task<Sources> ReadSources(bool requireFresh = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var epoch = Volatile.Read(ref _topologyEpoch);
            var now = Environment.TickCount64;
            if (!requireFresh && attempt == 0)
            {
                lock (_sourcesCacheGate)
                {
                    if (_cachedSources is { } hit && hit.Epoch == epoch && now - hit.Tick < SourcesCacheTtlMs)
                        return hit.Value;
                }
            }
            var outputs = await setup.ReadDisplayOutputs();
            var primary = SetupPayload.FindOutput(outputs, WindowsDisplay.PrimaryMonitorId(), Screen.PrimaryScreen?.DeviceName);
            if (primary is null) throw new InvalidOperationException(Text("无法验证 Windows 主屏身份。", "Could not verify the Windows primary display."));

            var virtualDisplays = new List<DisplayLayoutPlan.VirtualDisplay>();
            var targets = new Dictionary<Guid, WindowsDisplay.Target>();
            foreach (var target in WindowsDisplay.FindVirtualDisplays())
            {
                var capture = SetupPayload.FindOutput(outputs, target.MonitorId, target.Name);
                if (capture is not { } id || id == primary || target.MonitorId is not { } path) continue;
                if (targets.TryAdd(id, target))
                    virtualDisplays.Add(new(path, id, WindowsDisplay.Modes(target)));
            }
            var result = new Sources(primary.Value, virtualDisplays.ToArray(), targets);
            if (Volatile.Read(ref _topologyEpoch) == epoch)
            {
                lock (_sourcesCacheGate)
                    _cachedSources = (epoch, Environment.TickCount64, result);
                return result;
            }
            // Topology changed while display-probe was running; re-read once so Reconcile never consumes a stale snapshot.
            if (attempt == 1) return result;
        }
        throw new InvalidOperationException(Text("无法验证 Windows 主屏身份。", "Could not verify the Windows primary display."));
    }

    internal static bool SameRunningRoute(DisplayLayoutPlan.Route a, DisplayLayoutPlan.Route b) =>
        StringComparer.Ordinal.Equals(a.Connector, b.Connector) &&
        StringComparer.OrdinalIgnoreCase.Equals(a.Edid, b.Edid) &&
        a.CaptureId == b.CaptureId &&
        a.VideoPort == b.VideoPort &&
        a.Profile.Width == b.Profile.Width &&
        a.Profile.Height == b.Profile.Height &&
        a.Profile.Fps == b.Profile.Fps &&
        StringComparer.Ordinal.Equals(a.Profile.QualityMode, b.Profile.QualityMode);

    static bool IsCoveredForResume(OutputStatus? output) =>
        output is { Occupied:false, State:"waiting_host", LastError:null or "", PowerState:"waking" or "wake_failed" };

    internal static bool CanResumeCoveredOutput(OutputStatus? output, DisplayLayoutPlan.Route current,
        DisplayLayoutPlan.Route wanted, string? savedMonitorPath, string? liveMonitorPath, Mode liveMode) =>
        IsCoveredForResume(output) &&
        SameRunningRoute(current, wanted) && !string.IsNullOrWhiteSpace(savedMonitorPath) &&
        StringComparer.OrdinalIgnoreCase.Equals(savedMonitorPath, liveMonitorPath) && Profiles.Supports(liveMode, wanted.Profile);

    async Task Reconcile(BoxClient client, BoxStatus status, Sources sources,CancellationToken cancellation=default,bool deferTrim=false,
        Func<bool>? canResume=null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!_preferences.MatchesAppliedSplit(status)) return;
        var displays = _preferences.RequestedSplit(status) is not null ? status.SplitDisplays ?? [] : _preferences.Eligible(status);
        var bindings = LoadBindings(status.DeviceId, displays, sources.Virtual);
        var qualityMode = _supportsQualityModes
            ? StreamingPerformanceStore.ToProfileHint(StreamingPerformanceStore.Read(settings))
            : null;
        var effectiveMaxBitrate = _hardwareMaxBitrateKbps;
        if (status.PerOutputMaxBitrateKbps > 0)
        {
            var sharedBudget = status.PerOutputMaxBitrateKbps * Math.Max(1, displays.Length);
            effectiveMaxBitrate = effectiveMaxBitrate is > 0 ? Math.Min(effectiveMaxBitrate.Value, sharedBudget) : sharedBudget;
        }
        var plan = DisplayLayoutPlan.Create(displays, sources.Virtual, bindings, sources.Primary, _preferences.Experimental, _exactModes, qualityMode, _platform, effectiveMaxBitrate);
        var routes = plan.Routes.ToDictionary(route => route.Connector, StringComparer.Ordinal);
        var reported = (status.Outputs ?? []).GroupBy(output => output.Connector, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var refreshAfterUnlock = _refreshAfterUnlock;
        _refreshAfterUnlock = false;
        var toStop = new List<string>();
        var toResume = new List<(DisplayLayoutPlan.Route Route,RunningOutput Existing,WindowsDisplay.Target Target)>();
        var drifted = new List<(string Connector, WindowsDisplay.Target Target, DisplayLayoutPlan.Route Route, bool SharedEdid)>();
        var displayByConnector = displays.ToDictionary(d => d.Connector, StringComparer.Ordinal);
        foreach (var (connector, existing) in _running.ToArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (canResume?.Invoke() == false) return;
            var output = reported.GetValueOrDefault(connector);
            // Restart user-mode capture after unlock because it can lose access to the interactive desktop.
            var needsUnlockRefresh = refreshAfterUnlock && !existing.Capture.ServiceBacked;
            var captureAlive = !needsUnlockRefresh && await existing.Capture.CheckRunningAsync(cancellation,
                requireConfirmation:canResume is not null && IsCoveredForResume(output));
            if (canResume?.Invoke() == false) return;
            if (captureAlive && routes.TryGetValue(connector, out var wanted) && SameRunningRoute(wanted, existing.Route) &&
                displays.Any(display => display.Active && display.Connector == connector) &&
                sources.Targets.TryGetValue(existing.Route.CaptureId, out var target))
            {
                try
                {
                    var mode = WindowsDisplay.Current(target);
                    if (canResume is not null && CanResumeCoveredOutput(output,existing.Route,wanted,existing.Target.MonitorId,target.MonitorId,mode))
                    {
                        if (Environment.TickCount64 >= _retryAfter.GetValueOrDefault(connector))
                            toResume.Add((wanted,existing,target));
                        continue;
                    }
                    if (output is { Occupied:true } || output?.State is not (null or "starting" or "rendering_unverified" or "streaming"))
                    {
                        Drop(connector);
                        toStop.Add(connector);
                        continue;
                    }
                    if (!Profiles.Supports(mode,existing.Route.Profile))
                    {
                        if (OnApplyModesAndLayout is not null)
                        {
                            var shared = displayByConnector.GetValueOrDefault(connector)?.SharedEdid ?? existing.SharedEdid;
                            drifted.Add((connector, target, existing.Route, shared));
                        }
                        else WindowsDisplay.Apply(target,existing.Route.Profile);
                    }
                    continue;
                }
                catch(InvalidOperationException error) { _errors[connector]=error.Message; }
            }
            Drop(connector);
            toStop.Add(connector);
        }
        if (toResume.Count > 0)
        {
            var results = await Task.WhenAll(toResume.Select(async item =>
            {
                try
                {
                    await client.ApplyOutput(status.DisplayGeneration,item.Route,cancellation);
                    return (Item:item, Error:(Exception?)null);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException or IOException or JsonException)
                { return (Item:item, Error:(Exception?)error); }
            }));
            foreach (var (item, error) in results)
            {
                var connector = item.Route.Connector;
                if (error is null)
                {
                    _running[connector] = item.Existing with {Route=item.Route,Target=item.Target};
                    _errors.Remove(connector);
                    _retryAfter.Remove(connector);
                }
                else if (error is BoxRequestException {Code:"PLAYER_START_FAILED" or "VIDEO_PAIR_REQUIRED"})
                {
                    Drop(connector);
                    toStop.Add(connector);
                }
                else
                {
                    _errors[connector] = error.Message;
                    _retryAfter[connector] = Environment.TickCount64 + 1_000;
                }
            }
        }
        if (canResume?.Invoke() == false) return;
        if (toStop.Count > 0)
        {
            var stopResults = await Task.WhenAll(toStop.Select(async connector =>
            {
                try { await client.StopOutput(connector, cancellation,keepCover:routes.ContainsKey(connector)); return (connector, Error: (string?)null); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException)
                { return (connector, Error: (string?)error.Message); }
            }));
            foreach (var (connector, error) in stopResults)
                if (error is not null) _errors[connector] = error;
        }

        foreach (var connector in _errors.Keys.Where(connector => displays.All(display => display.Connector != connector)).ToArray())
            _errors.Remove(connector);
        foreach (var connector in plan.Unavailable)
            _errors[connector] = _exactModes&&displays.FirstOrDefault(display=>display.Connector==connector) is { } output&&DisplayLayoutPlan.ExactProfile(output) is { } requested
                ? Text($"需准备 {requested.Width} × {requested.Height}。请点连接。", $"Prepare {requested.Width} × {requested.Height} by selecting Connect.")
                : Text("正在等待可用的独立显示输出。", "Waiting for an independent display output.");

        var toStart = new List<DisplayLayoutPlan.Route>();
        foreach (var route in plan.Routes)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_running.ContainsKey(route.Connector) || Environment.TickCount64 < _retryAfter.GetValueOrDefault(route.Connector))
                continue;
            if (!displays.Any(display => display.Connector == route.Connector && display.Active))
            {
                _errors[route.Connector] = Text("接收端尚未启用此输出。", "The receiver has not activated this output.");
                continue;
            }
            toStart.Add(route);
        }
        if (toStart.Count > 0)
        {
            // Verify fresh sources once and apply Windows display modes + saved layout atomically,
            // then launch capture instances + receiver pairing/apply in parallel.
            var freshSources = await ReadSources(requireFresh: true);
            var prepared = new List<(DisplayLayoutPlan.Route Route, WindowsDisplay.Target Fresh, bool SharedEdid)>();
            var retryDelay = Environment.TickCount64 < _fastRetryUntil ? 2_000 : 12_000;
            if (OnApplyModesAndLayout is not null)
            {
                var pending = new List<PendingOutputApply>(toStart.Count);
                foreach (var route in toStart)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var target = sources.Targets[route.CaptureId];
                        if (!freshSources.Targets.TryGetValue(route.CaptureId, out var fresh) ||
                            !StringComparer.OrdinalIgnoreCase.Equals(target.MonitorId, fresh.MonitorId))
                            throw new InvalidOperationException(Text("Windows 虚拟屏已变化。", "The Windows virtual display changed."));
                        var shared = displayByConnector.GetValueOrDefault(route.Connector)?.SharedEdid ?? false;
                        pending.Add(new PendingOutputApply(status.DeviceId, route.Connector, route.Edid, shared, fresh, route.Profile));
                        prepared.Add((route, fresh, shared));
                    }
                    catch (InvalidOperationException error)
                    {
                        _errors[route.Connector] = error.Message;
                        _retryAfter[route.Connector] = Environment.TickCount64 + retryDelay;
                    }
                }
                if (pending.Count > 0)
                {
                    try
                    {
                        var applied = await OnApplyModesAndLayout(pending, cancellation);
                        if (!applied)
                        {
                            prepared.Clear();
                        }
                        else
                        {
                            var liveAfter = WindowsDisplay.FindVirtualDisplays();
                            for (var i = 0; i < prepared.Count; i++)
                            {
                                var item = prepared[i];
                                var updated = liveAfter.FirstOrDefault(v =>
                                    (!string.IsNullOrWhiteSpace(item.Fresh.MonitorId) && StringComparer.OrdinalIgnoreCase.Equals(v.MonitorId, item.Fresh.MonitorId)) ||
                                    StringComparer.OrdinalIgnoreCase.Equals(v.Name, item.Fresh.Name));
                                if (updated is not null)
                                    prepared[i] = (item.Route, updated, item.SharedEdid);
                            }
                        }
                    }
                    catch (InvalidOperationException error)
                    {
                        foreach (var item in prepared)
                        {
                            _errors[item.Route.Connector] = error.Message;
                            _retryAfter[item.Route.Connector] = Environment.TickCount64 + retryDelay;
                        }
                        prepared.Clear();
                    }
                }
            }
            else
            {
                foreach (var route in toStart)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var target = sources.Targets[route.CaptureId];
                        if (!freshSources.Targets.TryGetValue(route.CaptureId, out var fresh) ||
                            !StringComparer.OrdinalIgnoreCase.Equals(target.MonitorId, fresh.MonitorId))
                            throw new InvalidOperationException(Text("Windows 虚拟屏已变化。", "The Windows virtual display changed."));
                        var shared = displayByConnector.GetValueOrDefault(route.Connector)?.SharedEdid ?? false;
                        WindowsDisplay.Apply(fresh, route.Profile);
                        InvalidateTopologyCache();
                        prepared.Add((route, fresh, shared));
                    }
                    catch (InvalidOperationException error)
                    {
                        _errors[route.Connector] = error.Message;
                        _retryAfter[route.Connector] = Environment.TickCount64 + retryDelay;
                    }
                }
            }
            if (prepared.Count > 0)
            {
                var startResults = await Task.WhenAll(prepared.Select(async item =>
                {
                    try
                    {
                        var running = await StartOutput(client, status.DeviceId, item.Route, item.Fresh, item.SharedEdid, cancellation);
                        return (item.Route.Connector, Running: (RunningOutput?)running, Error: (string?)null, Canceled: false);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        return (item.Route.Connector, Running: (RunningOutput?)null, Error: (string?)null, Canceled: true);
                    }
                    catch (Exception error) when (error is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception or HttpRequestException or UnauthorizedAccessException or OperationCanceledException)
                    {
                        return (item.Route.Connector, Running: (RunningOutput?)null, Error: (string?)error.Message, Canceled: false);
                    }
                }));
                var canceled = startResults.Any(r => r.Canceled) || cancellation.IsCancellationRequested;
                foreach (var (connector, running, error, _) in startResults)
                {
                    if (canceled)
                    {
                        if (running is not null)
                        {
                            running.Capture.Dispose();
                            await StopRemoteOutput(client, connector,keepCover:true);
                        }
                        continue;
                    }
                    if (running is not null)
                    {
                        _running[connector] = running;
                        _errors.Remove(connector);
                    }
                    else if (error is not null)
                    {
                        _errors[connector] = error;
                        _retryAfter[connector] = Environment.TickCount64 + retryDelay;
                    }
                }
                if (canceled) cancellation.ThrowIfCancellationRequested();
            }
        }
        else if (drifted.Count > 0 && OnApplyModesAndLayout is not null)
        {
            var pendingDrift = drifted.Select(d => new PendingOutputApply(status.DeviceId, d.Connector, d.Route.Edid, d.SharedEdid, d.Target, d.Route.Profile)).ToArray();
            try { await OnApplyModesAndLayout(pendingDrift, cancellation); }
            catch (InvalidOperationException error)
            {
                foreach (var d in drifted) _errors[d.Connector] = error.Message;
            }
        }
        if (!deferTrim) reservations.Trim();
        if (toStop.Count > 0 && toStart.Count == 0 && drifted.Count == 0 && OnApplyModesAndLayout is not null)
        {
            try { await OnApplyModesAndLayout([], cancellation); }
            catch (InvalidOperationException) { }
        }
    }

    async Task<RunningOutput> StartOutput(BoxClient client, string deviceId, DisplayLayoutPlan.Route route, WindowsDisplay.Target fresh, bool sharedEdid, CancellationToken cancellation)
    {
        var root = Path.Combine(settings, "capture-outputs", route.VideoPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var capture = new ManagedCapture(settings);
        var touchedReceiver=false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            StageCapture(root);
            await capture.Start(route.CaptureId, SetupPayload.CaptureHash, client.Address, route.VideoPort, root,cancellation);

            var status = await client.Status(cancellation);
            var certOverride = capture.ServiceBacked && File.Exists(CaptureService.SlotCertPath(route.VideoPort))
                ? CaptureService.SlotCertPath(route.VideoPort) : null;
            var pairing = new ManagedVideoPairing(Path.Combine(root, "config"), route.VideoPort, certOverride);
            await pairing.Ensure(client.Address, deviceId, () => {
                touchedReceiver=true;
                return client.PairOutput(status.DisplayGeneration, route,cancellation);
            },cancellation);
            for (var attempt = 0; attempt < 30; ++attempt)
            {
                status = await client.Status(cancellation);
                if (status.Outputs?.Any(output => output.Connector == route.Connector && output.State == "video_pairing") != true)
                    break;
                await Task.Delay(100,cancellation);
            }
            touchedReceiver=true;
            await client.ApplyOutput(status.DisplayGeneration, route,cancellation);
            return new RunningOutput(route, capture, fresh, sharedEdid);
        }
        catch
        {
            capture.Dispose();
            if(touchedReceiver)await StopRemoteOutput(client,route.Connector,keepCover:true);
            throw;
        }
    }

    static async Task StopRemoteOutput(BoxClient client,string connector,bool keepCover=false)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await client.StopOutput(connector,deadline.Token,keepCover); }
        catch(Exception error) when(error is HttpRequestException or OperationCanceledException or BoxRequestException or IOException) { }
    }

    void StageCapture(string destination)
    {
        var source = Path.Combine(settings, "capture");
        var executable = Path.Combine(destination, "sunshine.exe");
        if (SetupPayload.Matches(executable, SetupPayload.CaptureHash) && Directory.Exists(Path.Combine(destination, "assets")))
            return;

        foreach (var asset in Directory.EnumerateFiles(Path.Combine(source, "assets"), "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(destination, Path.GetRelativePath(source, asset));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(asset, path, overwrite: true);
        }
        Directory.CreateDirectory(destination);
        var temporary = executable + ".pending";
        try
        {
            File.Copy(Path.Combine(source, "sunshine.exe"), temporary, overwrite: true);
            File.Move(temporary, executable, overwrite: true);
        }
        finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
    }

    DisplayLayoutPlan.Binding[] LoadBindings(string deviceId, DisplayInfo[] displays, DisplayLayoutPlan.VirtualDisplay[] virtualDisplays)
    {
        if (deviceId.Length != 32 || !deviceId.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid receiver ID.");
        var path = Path.Combine(settings, $"outputs-{deviceId}.json");
        DisplayLayoutPlan.Binding[] saved = [];
        if (File.Exists(path))
        {
            try { saved = JsonSerializer.Deserialize<DisplayLayoutPlan.Binding[]>(File.ReadAllText(path)) ?? []; }
            catch (Exception error) when (error is JsonException or IOException) { saved = []; }
        }
        reservations.TrackPreviousBindings(saved);
        var resolved = DisplayLayoutPlan.FollowDisplayIdentities(saved, displays);
        var bindings = reservations.Bind(deviceId, displays, virtualDisplays, resolved);
        var known = bindings.Concat(saved.Where(old => bindings.All(binding => binding.Connector != old.Connector &&
            (string.IsNullOrEmpty(old.Edid)||!StringComparer.OrdinalIgnoreCase.Equals(binding.Edid,old.Edid)))))
            .OrderBy(binding => binding.Connector, StringComparer.Ordinal).ToArray();
        if (!known.SequenceEqual(saved))
        {
            var temporary = path + ".pending";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(known));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
        }
        return bindings;
    }

    void Drop(string connector)
    {
        if (_running.Remove(connector, out var output)) output.Capture.Dispose();
    }

    async Task DropAsync(string connector, CancellationToken cancellation = default)
    {
        if (_running.Remove(connector, out var output))
        {
            await output.Capture.StopAsync(cancellation).ConfigureAwait(false);
            output.Capture.Dispose();
        }
    }

    internal async Task StopAsync(CancellationToken cancellation = default)
    {
        _requested = false;
        _nextTopologyCheck = 0;
        _growthRequested = 0;
        _refreshAfterUnlock = false;
        var captures = new List<ManagedCapture>(_running.Count);
        foreach (var connector in _running.Keys.ToArray())
        {
            if (_running.Remove(connector, out var output)) captures.Add(output.Capture);
        }
        // Keep the continuation on the calling (UI) synchronization context so reservations.Release()
        // and display cleanup never race across parallel DisconnectAllAsync tasks.
        if (captures.Count > 0)
        {
            await Task.WhenAll(captures.Select(c => c.StopAsync(cancellation)));
            foreach (var c in captures) c.Dispose();
        }
        if (_receiver is { } receiver)
        {
            reservations.Release(receiver);
            _receiver = null;
        }
        _errors.Clear();
        _retryAfter.Clear();
    }

    internal void Stop()
    {
        _requested = false;
        _nextTopologyCheck = 0;
        _growthRequested = 0;
        _refreshAfterUnlock = false;
        foreach (var connector in _running.Keys.ToArray()) Drop(connector);
        if (_receiver is { } receiver)
        {
            reservations.Release(receiver);
            _receiver = null;
        }
        _errors.Clear();
        _retryAfter.Clear();
    }

    public void Dispose() => Stop();
}
