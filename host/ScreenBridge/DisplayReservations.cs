namespace ScreenBridge;

sealed class DisplayReservations(Func<IReadOnlyList<WindowsDisplay.Target>> enumerate, Func<WindowsDisplay.Target,bool> detach)
{
    internal DisplayReservations() : this(() => WindowsDisplay.FindVirtualDisplays(useCache:false), target =>
    {
        if (!WindowsDisplay.FindPhysicalDisplays(false).Any(p=>p.Primary && p.Bounds.Location==Point.Empty)) return false;
        WindowsDisplay.Recall(target);
        return WindowsDisplay.DetachVirtualDisplay(target);
    }) { }
    sealed record Assignment(string Receiver, DisplayLayoutPlan.Binding Binding);
    readonly List<Assignment> _assigned = [];
    readonly HashSet<string> _owned = new(StringComparer.OrdinalIgnoreCase);
    int _pendingAllocations;
    long _nextCleanupRetry;

    // Connection tasks share the UI synchronization context. The last task reconciles
    // unclaimed displays, including those activated before a cancellation or failure.
    internal IDisposable DeferCleanup()
    {
        ++_pendingAllocations;
        return new CleanupLease(this);
    }

    sealed class CleanupLease(DisplayReservations reservations) : IDisposable
    {
        bool finished;
        public void Dispose()
        {
            if (finished) return;
            finished = true;
            if (--reservations._pendingAllocations == 0) reservations.Trim();
        }
    }

    internal DisplayLayoutPlan.Binding[] Snapshot(string receiver) => _assigned
        .Where(item => item.Receiver == receiver).Select(item => item.Binding).ToArray();

    internal bool IsAssigned(string monitorPath) => _assigned.Any(a=>StringComparer.OrdinalIgnoreCase.Equals(a.Binding.MonitorPath,monitorPath));

    internal int Required(string receiver, int localDemand) =>
        localDemand + _assigned.Count(assignment => assignment.Receiver != receiver);

    internal DisplayLayoutPlan.Binding[] Bind(string receiver, DisplayInfo[] displays, DisplayLayoutPlan.VirtualDisplay[] sources,
        DisplayLayoutPlan.Binding[] saved, string? onlyConnector=null)
    {
        bool InScope(Assignment assignment) => assignment.Receiver == receiver && (onlyConnector is null || assignment.Binding.Connector == onlyConnector);
        var existing = DisplayLayoutPlan.FollowDisplayIdentities(
            _assigned.Where(InScope).Select(assignment => assignment.Binding),displays);
        var blocked = _assigned.Where(assignment => !InScope(assignment)).Select(assignment => assignment.Binding).ToArray();
        if (onlyConnector is not null) displays = displays.Where(d=>d.Connector==onlyConnector).ToArray();
        var paths = blocked.Select(binding => binding.MonitorPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = sources.Where(source => !paths.Contains(source.MonitorPath)).ToArray();
        var connected = displays.Select(display => display.Connector).ToHashSet(StringComparer.Ordinal);
        var remembered = new List<DisplayLayoutPlan.Binding>();
        var rememberedConnectors = new HashSet<string>(StringComparer.Ordinal);
        var rememberedPaths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (var binding in existing.Concat(saved.Where(b => connected.Contains(b.Connector))))
        {
            if (string.IsNullOrWhiteSpace(binding.Connector) || string.IsNullOrWhiteSpace(binding.MonitorPath)) continue;
            if (rememberedConnectors.Contains(binding.Connector) || rememberedPaths.Contains(binding.MonitorPath)) continue;
            rememberedConnectors.Add(binding.Connector);
            rememberedPaths.Add(binding.MonitorPath);
            remembered.Add(binding);
        }
        var proposed = DisplayLayoutPlan.Bind(displays, available, remembered).Where(binding => connected.Contains(binding.Connector) &&
            available.Any(source=>source.MonitorPath.Equals(binding.MonitorPath,StringComparison.OrdinalIgnoreCase))).ToArray();
        var occupied = blocked.Select(binding => binding.Slot).Append(0).ToHashSet();
        foreach (var current in existing.Where(current => proposed.Any(binding => binding.Connector == current.Connector))) occupied.Add(current.Slot);
        var accepted = new List<DisplayLayoutPlan.Binding>(proposed.Length);
        for (var i=0; i<proposed.Length; ++i)
        {
            var binding = proposed[i];
            var retained = existing.FirstOrDefault(current => current.Connector == binding.Connector);
            if (retained is not null && retained.Slot is >= 1 and < DisplayLayoutPlan.MaximumOutputs)
            {
                accepted.Add(binding with { Slot = retained.Slot });
                continue;
            }
            var slot = Math.Max(1,binding.Slot);
            if (occupied.Contains(slot) || slot>=DisplayLayoutPlan.MaximumOutputs)
            {
                slot=1;
                while (slot < DisplayLayoutPlan.MaximumOutputs && occupied.Contains(slot)) ++slot;
            }
            if (slot >= DisplayLayoutPlan.MaximumOutputs) continue;
            occupied.Add(slot);
            accepted.Add(binding with { Slot = slot });
        }
        var finalBindings = accepted.ToArray();
        _assigned.RemoveAll(assignment => InScope(assignment));
        _assigned.AddRange(finalBindings.Select(binding => new Assignment(receiver, binding)));
        _owned.UnionWith(finalBindings.Select(binding => binding.MonitorPath));
        return finalBindings;
    }

    internal void Release(string receiver)
    {
        _assigned.RemoveAll(assignment => assignment.Receiver == receiver);
        Trim();
    }

    internal void Retain(string receiver,IReadOnlySet<string> connectors,bool deferTrim=false)
    {
        _assigned.RemoveAll(assignment=>assignment.Receiver==receiver&&!connectors.Contains(assignment.Binding.Connector));
        if(!deferTrim)Trim();
    }

    internal void TrackEnabled(IReadOnlySet<string?> previous)
    {
        foreach(var target in enumerate())
            if(target.MonitorId is { } identity&&!previous.Contains(identity))_owned.Add(identity);
    }

    internal void TrackPreviousBindings(IEnumerable<DisplayLayoutPlan.Binding> bindings)
        => _owned.UnionWith(bindings.Where(binding=>!string.IsNullOrWhiteSpace(binding?.MonitorPath)).Select(binding=>binding.MonitorPath));

    internal void RetryCleanupIfDue()
    {
        if (_nextCleanupRetry != 0 && Environment.TickCount64 >= _nextCleanupRetry) Trim();
    }

    internal void Trim()
    {
        if (_pendingAllocations != 0 || _owned.Count == 0) return;
        _nextCleanupRetry = 0;
        var claimed = _assigned.Select(assignment => assignment.Binding.MonitorPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_owned.IsSubsetOf(claimed)) return;
        var active = enumerate();
        foreach (var target in active)
        {
            if (target.MonitorId is not { } path || claimed.Contains(path) || !_owned.Contains(path)) continue;
            var live = WindowsDisplay.UniqueSecondary(target, enumerate());
            if (live is not null && detach(live)) _owned.Remove(path);
            else _nextCleanupRetry = Environment.TickCount64 + 5000;
        }
    }
}
