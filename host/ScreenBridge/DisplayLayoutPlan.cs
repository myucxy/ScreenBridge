namespace ScreenBridge;

static class DisplayLayoutPlan
{
    internal sealed record VirtualDisplay(string MonitorPath, Guid CaptureId, Mode[] Modes);
    internal sealed record Binding(string Connector, string? Edid, string MonitorPath, int Slot);
    internal sealed record Route(string Connector, string? Edid, Guid CaptureId, Profile Profile, int VideoPort);
    internal sealed record Result(IReadOnlyList<Route> Routes, IReadOnlyList<string> Unavailable);

    internal const int PortInterval = 32;
    internal const int MaximumOutputs = (65514 - ManagedCapture.VideoPort) / PortInterval + 1;
    static readonly Profile SmallDisplay = new(1280, 720, 60, 10000);

    internal const int WyseAggregateBitrateKbps = 32000;
    internal const int AndroidMaxBitrateKbps = 20000;

    internal static Profile? ExactProfile(DisplayInfo display) => ExactProfile(display, null, null);

    internal static Profile? ExactProfile(DisplayInfo display, string? qualityMode, string? platform = null)
    {
        var mode=display.Current;
        var fps=(int)Math.Round(mode.Rate);
        // Windows EnumDisplaySettingsW truncates 59.94 Hz monitors to integer 59 Hz; normalize to 60 fps.
        if(fps==59&&Math.Abs(mode.Rate-59)<=0.2)fps=60;
        var longSide=Math.Max(mode.Width,mode.Height);
        var shortSide=Math.Min(mode.Width,mode.Height);
        if(!display.Active||display.LinkBad||mode.Width<640||mode.Height<480||longSide>3840||shortSide>2160||
            (mode.Width&1)!=0||(mode.Height&1)!=0||fps is <24 or >75)return null;
        var maxBitrate = StringComparer.OrdinalIgnoreCase.Equals(platform, "android") ? AndroidMaxBitrateKbps : 80000;
        var bitrate=Math.Clamp((int)(20000d*mode.Width*mode.Height*fps/(1920d*1080*60)),8000,maxBitrate);
        return new Profile(mode.Width,mode.Height,fps,bitrate,qualityMode);
    }

    internal static IReadOnlyList<Route> ApplyAggregateBitrateBudget(IReadOnlyList<Route> routes, string? platform, int? hardwareMaxBitrateKbps = null)
    {
        if (routes.Count == 0 || StringComparer.OrdinalIgnoreCase.Equals(platform, "windows"))
            return routes;
        var budget = StringComparer.OrdinalIgnoreCase.Equals(platform, "android")
            ? AndroidMaxBitrateKbps
            : hardwareMaxBitrateKbps is > 0 ? hardwareMaxBitrateKbps.Value : WyseAggregateBitrateKbps;
        if (routes.Count == 1)
        {
            var single = routes[0];
            if (single.Profile.BitrateKbps <= budget) return routes;
            return [single with { Profile = single.Profile with { BitrateKbps = Math.Max(8000, budget) } }];
        }
        var total = routes.Sum(r => r.Profile.BitrateKbps);
        if (total <= budget) return routes;

        // Iterative water-filling respects the 8 Mbps per-route floor while strictly honoring the aggregate budget.
        var assigned = new int[routes.Count];
        var fixedFloor = new bool[routes.Count];
        var remainingBudget = budget;
        while (true)
        {
            var freeIndices = new List<int>(routes.Count);
            var freeSum = 0;
            for (var i = 0; i < routes.Count; i++)
            {
                if (!fixedFloor[i])
                {
                    freeIndices.Add(i);
                    freeSum += routes[i].Profile.BitrateKbps;
                }
            }
            if (freeIndices.Count == 0 || freeSum == 0) break;
            var hitFloor = false;
            var scale = (double)Math.Max(0, remainingBudget) / freeSum;
            foreach (var i in freeIndices)
            {
                var proposed = (int)Math.Round(routes[i].Profile.BitrateKbps * scale);
                if (proposed <= 8000)
                {
                    assigned[i] = 8000;
                    fixedFloor[i] = true;
                    remainingBudget -= 8000;
                    hitFloor = true;
                }
            }
            if (!hitFloor)
            {
                var allocated = 0;
                for (var idx = 0; idx < freeIndices.Count; idx++)
                {
                    var i = freeIndices[idx];
                    var val = idx == freeIndices.Count - 1
                        ? Math.Clamp(remainingBudget - allocated, 8000, routes[i].Profile.BitrateKbps)
                        : Math.Clamp((int)Math.Round(routes[i].Profile.BitrateKbps * scale), 8000, routes[i].Profile.BitrateKbps);
                    assigned[i] = val;
                    allocated += val;
                }
                break;
            }
        }
        return routes.Select((r, i) => r with { Profile = r.Profile with { BitrateKbps = Math.Clamp(assigned[i], 8000, r.Profile.BitrateKbps) } }).ToArray();
    }

    internal static Binding[] FollowDisplayIdentities(IEnumerable<Binding> saved, DisplayInfo[] displays)
    {
        var history=saved.ToArray();
        return displays.Select(display=>{
            var matching=history.Where(binding=>StringComparer.OrdinalIgnoreCase.Equals(binding.Edid,display.EdidSha256)).ToArray();
            var original=matching.FirstOrDefault(binding=>binding.Connector==display.Connector);
            if(original is null&&!display.SharedEdid&&!string.IsNullOrEmpty(display.EdidSha256)&&matching.Length==1&&
                displays.Count(other=>StringComparer.OrdinalIgnoreCase.Equals(other.EdidSha256,display.EdidSha256))==1)
                original=matching[0];
            return original is null?null:original with {Connector=display.Connector};
        }).OfType<Binding>().ToArray();
    }

    internal static Binding[] Bind(IEnumerable<DisplayInfo> connected, IEnumerable<VirtualDisplay> sources, IEnumerable<Binding> saved)
    {
        var displays = connected.ToArray();
        var connectedNames = displays.Select(display => display.Connector).ToHashSet(StringComparer.Ordinal);
        var bindings = new List<Binding>();
        var seenConnectors = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Prefer bindings belonging to currently connected outputs when deduplicating corrupt MonitorPath entries.
        foreach (var entry in saved.OrderByDescending(b => connectedNames.Contains(b.Connector)))
        {
            if (string.IsNullOrWhiteSpace(entry.Connector) || string.IsNullOrWhiteSpace(entry.MonitorPath)) continue;
            if (!seenConnectors.Add(entry.Connector) || !seenPaths.Add(entry.MonitorPath)) continue;
            bindings.Add(entry);
        }
        var paths = sources.Select(source => source.MonitorPath).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var display in displays.OrderByDescending(display => display.Primary).ThenBy(display => display.Connector, StringComparer.Ordinal))
        {
            var old = bindings.FindIndex(binding => binding.Connector == display.Connector);
            if (old >= 0 && paths.Contains(bindings[old].MonitorPath, StringComparer.OrdinalIgnoreCase) &&
                !bindings.Where((_, idx) => idx != old).Any(other => StringComparer.OrdinalIgnoreCase.Equals(other.MonitorPath, bindings[old].MonitorPath)))
            {
                bindings[old] = bindings[old] with { Edid = display.EdidSha256 };
                continue;
            }
            var path = paths.FirstOrDefault(candidate => !bindings.Any(binding =>
                candidate.Equals(binding.MonitorPath, StringComparison.OrdinalIgnoreCase)));
            if (path is null)
            {
                var vacant = bindings.FirstOrDefault(binding => !connectedNames.Contains(binding.Connector) &&
                    paths.Contains(binding.MonitorPath, StringComparer.OrdinalIgnoreCase));
                if (vacant is not null)
                {
                    path = vacant.MonitorPath;
                    bindings.Remove(vacant);
                    old = bindings.FindIndex(binding => binding.Connector == display.Connector);
                }
            }
            if (path is null) continue;
            if (old >= 0)
            {
                bindings[old] = bindings[old] with { Edid = display.EdidSha256, MonitorPath = path };
                continue;
            }
            var slot = 0;
            while (bindings.Any(binding => binding.Slot == slot)) slot++;
            bindings.Add(new(display.Connector, display.EdidSha256, path, slot));
        }
        return bindings.ToArray();
    }

    // Explicit monitor paths identify virtual screens even when Windows renumbers DISPLAY names.
    internal static Result Create(IEnumerable<DisplayInfo> outputs, IEnumerable<VirtualDisplay> virtualDisplays,
        IEnumerable<Binding> bindings, Guid primaryCaptureId, bool experimental = false, bool exact = false,
        string? qualityMode = null, string? platform = null, int? hardwareMaxBitrateKbps = null)
    {
        var byConnector = outputs.Where(output => !string.IsNullOrWhiteSpace(output.Connector))
            .ToLookup(output => output.Connector, StringComparer.Ordinal);
        var byPath = virtualDisplays.Where(display => !string.IsNullOrWhiteSpace(display.MonitorPath))
            .ToLookup(display => display.MonitorPath, StringComparer.OrdinalIgnoreCase);
        var assignments = bindings.ToArray();
        var assignedOutputs = assignments.ToLookup(binding => binding.Connector, StringComparer.Ordinal);
        var assignedPaths = assignments.ToLookup(binding => binding.MonitorPath, StringComparer.OrdinalIgnoreCase);
        var assignedSlots = assignments.ToLookup(binding => binding.Slot);
        var captureIds = byPath.SelectMany(group => group).ToLookup(display => display.CaptureId);
        var routes = new List<Route>();
        var unavailable = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var output in byConnector.OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var pair = assignedOutputs[output.Key].ToArray();
            if (output.Count() != 1 || pair.Length != 1 || assignedPaths[pair[0].MonitorPath].Count() != 1 ||
                assignedSlots[pair[0].Slot].Count() != 1 || byPath[pair[0].MonitorPath].Count() != 1)
            {
                unavailable.Add(output.Key);
                continue;
            }
            var sink = output.Single();
            var binding = pair[0];
            var source = byPath[binding.MonitorPath].Single();
            var profile = exact
                ? ExactProfile(sink, qualityMode, platform)
                : Profiles.Available(sink, source.Modes, experimental).FirstOrDefault() is { } compat ? compat with { QualityMode = qualityMode } : null;
            if(exact && profile is not null && !source.Modes.Any(mode=>Profiles.Supports(mode,profile)))profile=null;
            if (!exact && profile is null && ((sink.Modes ?? []).Any(mode => Profiles.Supports(mode, SmallDisplay)) ||
                sink.Active && sink.Current.Width >= 1024 && sink.Current.Height >= 720 &&
                (Math.Abs(sink.Current.Rate - 60) <= .3 || Math.Abs(sink.Current.Rate - 59) <= .2)) &&
                source.Modes.Any(mode => Profiles.Supports(mode, SmallDisplay)))
                profile = SmallDisplay with { QualityMode = qualityMode };

            // Port families occupy base −5 through base +21. Stop before the valid port range ends.
            var port = ManagedCapture.VideoPort + (long)binding.Slot * PortInterval;
            if (primaryCaptureId == Guid.Empty || source.CaptureId == Guid.Empty || source.CaptureId == primaryCaptureId ||
                captureIds[source.CaptureId].Count() != 1 || !StringComparer.OrdinalIgnoreCase.Equals(sink.EdidSha256, binding.Edid) ||
                profile is null || binding.Slot < 0 || binding.Slot >= MaximumOutputs)
            {
                unavailable.Add(output.Key);
                continue;
            }
            routes.Add(new Route(sink.Connector, sink.EdidSha256, source.CaptureId, profile, (int)port));
        }
        return new Result(ApplyAggregateBitrateBudget(routes, platform, hardwareMaxBitrateKbps), unavailable.ToArray());
    }
}
