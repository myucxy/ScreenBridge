using System.Text.Json;
using System.Text.Json.Nodes;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class MultiDisplay(string settings, SetupPayload setup, DisplayReservations reservations) : IDisposable
{
    readonly Dictionary<string, RunningOutput> _running = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _retryAfter = new(StringComparer.Ordinal);
    bool _requested;
    bool _exactModes;
    ReceiverPreferences _preferences = new();
    long _nextTopologyCheck;
    string? _receiver;
    long _lastResponse;
    int _growthRequested;
    bool _refreshAfterUnlock;
    long _fastRetryUntil;

    sealed record RunningOutput(DisplayLayoutPlan.Route Route, ManagedCapture Capture,WindowsDisplay.Target Target);
    sealed record Sources(Guid Primary, DisplayLayoutPlan.VirtualDisplay[] Virtual, Dictionary<Guid, WindowsDisplay.Target> Targets);

    internal bool Requested => _requested;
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
        var targetName = $"Wyse {deviceId}";
        foreach (var statePath in stateFiles)
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(statePath)) is not JsonObject doc ||
                    doc["root"]?["named_certs"] is not JsonArray certs) continue;
                var removed = false;
                for (var i = certs.Count - 1; i >= 0; i--)
                {
                    if (certs[i]?["name"] is JsonValue val && val.TryGetValue<string>(out var name) && name == targetName)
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

    internal async Task Connect(BoxClient client, BoxStatus status, ReceiverPreferences preferences, bool exactModes=false,CancellationToken cancellation=default)
    {
        var sources = await ReadSources();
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
        _lastResponse = Environment.TickCount64;
        var reservedElsewhere=reservations.Required(status.DeviceId,0);
        var staging=IncludeRunning(preferences,status,sources.Virtual.Length-reservedElsewhere);
        Select(staging);
        _retryAfter.Clear();
        try
        {
            await Reconcile(client,status,sources,cancellation);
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

    internal async Task Poll(BoxClient client, BoxStatus status, Func<int,Task>? grow = null)
    {
        if (!_requested || Environment.TickCount64 < _nextTopologyCheck) return;
        _lastResponse = Environment.TickCount64;
        _nextTopologyCheck = Environment.TickCount64 + 2_000;
        var demand = _preferences.Eligible(status).Length;
        if (demand > 0)
        {
            var existing=WindowsDisplay.FindVirtualDisplays().Select(display=>display.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var required=reservations.Required(status.DeviceId, demand);
            if (!WindowsDisplay.TryEnableVirtualDisplays(required) && grow is not null && _growthRequested != required)
            {
                _growthRequested = required;
                try { await grow(required); }
                catch { _growthRequested = 0; throw; }
            }
            reservations.TrackEnabled(existing);
        }
        await Reconcile(client, status, await ReadSources());
    }

    internal void Unreachable()
    {
        if (_requested && Environment.TickCount64 - _lastResponse >= 15_000) Stop();
    }

    async Task<Sources> ReadSources()
    {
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
        return new Sources(primary.Value, virtualDisplays.ToArray(), targets);
    }

    async Task Reconcile(BoxClient client, BoxStatus status, Sources sources,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        var displays = _preferences.Eligible(status);
        var bindings = LoadBindings(status.DeviceId, displays, sources.Virtual);
        var plan = DisplayLayoutPlan.Create(displays, sources.Virtual, bindings, sources.Primary, _preferences.Experimental, _exactModes);
        var routes = plan.Routes.ToDictionary(route => route.Connector, StringComparer.Ordinal);
        var reported = (status.Outputs ?? []).GroupBy(output => output.Connector, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var refreshAfterUnlock = _refreshAfterUnlock;
        _refreshAfterUnlock = false;
        var toStop = new List<string>();
        foreach (var (connector, existing) in _running.ToArray())
        {
            cancellation.ThrowIfCancellationRequested();
            // Only force-restart user-mode outputs after unlock; LocalSystem service-backed outputs stream seamlessly through Win+L.
            var needsUnlockRefresh = refreshAfterUnlock && !existing.Capture.ServiceBacked;
            var valid = !needsUnlockRefresh && routes.TryGetValue(connector, out var wanted) && wanted == existing.Route &&
                existing.Capture.Running && displays.Any(display => display.Active && display.Connector == connector);
            if (valid && reported.GetValueOrDefault(connector)?.State is null or "starting" or "rendering_unverified" or "streaming" &&
                sources.Targets.TryGetValue(existing.Route.CaptureId, out var target))
            {
                try
                {
                    if (!Profiles.Supports(WindowsDisplay.Current(target),existing.Route.Profile))
                        WindowsDisplay.Apply(target,existing.Route.Profile);
                    continue;
                }
                catch(InvalidOperationException error) { _errors[connector]=error.Message; }
            }
            Drop(connector);
            toStop.Add(connector);
        }
        if (toStop.Count > 0)
        {
            var stopResults = await Task.WhenAll(toStop.Select(async connector =>
            {
                try { await client.StopOutput(connector, cancellation); return (connector, Error: (string?)null); }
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
            // Verify fresh sources once and apply Windows display modes sequentially (global display topology),
            // then launch capture instances + receiver pairing/apply in parallel.
            var freshSources = await ReadSources();
            var prepared = new List<(DisplayLayoutPlan.Route Route, WindowsDisplay.Target Fresh)>();
            var retryDelay = Environment.TickCount64 < _fastRetryUntil ? 2_000 : 12_000;
            foreach (var route in toStart)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var target = sources.Targets[route.CaptureId];
                    if (!freshSources.Targets.TryGetValue(route.CaptureId, out var fresh) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(target.MonitorId, fresh.MonitorId))
                        throw new InvalidOperationException(Text("Windows 虚拟屏已变化。", "The Windows virtual display changed."));
                    WindowsDisplay.Apply(fresh, route.Profile);
                    prepared.Add((route, fresh));
                }
                catch (InvalidOperationException error)
                {
                    _errors[route.Connector] = error.Message;
                    _retryAfter[route.Connector] = Environment.TickCount64 + retryDelay;
                }
            }
            if (prepared.Count > 0)
            {
                var startResults = await Task.WhenAll(prepared.Select(async item =>
                {
                    try
                    {
                        var running = await StartOutput(client, status.DeviceId, item.Route, item.Fresh, cancellation);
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
                            await StopRemoteOutput(client, connector);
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
        reservations.Trim();
    }

    async Task<RunningOutput> StartOutput(BoxClient client, string deviceId, DisplayLayoutPlan.Route route, WindowsDisplay.Target fresh, CancellationToken cancellation)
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
            for (var attempt = 0; attempt < 12; ++attempt)
            {
                status = await client.Status(cancellation);
                if (status.Outputs?.Any(output => output.Connector == route.Connector && output.State == "video_pairing") != true)
                    break;
                await Task.Delay(250,cancellation);
            }
            touchedReceiver=true;
            await client.ApplyOutput(status.DisplayGeneration, route,cancellation);
            return new RunningOutput(route, capture, fresh);
        }
        catch
        {
            capture.Dispose();
            if(touchedReceiver)await StopRemoteOutput(client,route.Connector);
            throw;
        }
    }

    static async Task StopRemoteOutput(BoxClient client,string connector)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await client.StopOutput(connector,deadline.Token); }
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
