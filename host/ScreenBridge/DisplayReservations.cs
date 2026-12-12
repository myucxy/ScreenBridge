namespace ScreenBridge;

sealed class DisplayReservations
{
    sealed record Assignment(string Receiver, DisplayLayoutPlan.Binding Binding);
    readonly List<Assignment> _assigned = [];
    readonly HashSet<string> _owned = new(StringComparer.OrdinalIgnoreCase);

    internal DisplayLayoutPlan.Binding[] Snapshot(string receiver) => _assigned
        .Where(item => item.Receiver == receiver).Select(item => item.Binding).ToArray();

    internal int Required(string receiver, int localDemand) =>
        localDemand + _assigned.Count(assignment => assignment.Receiver != receiver);

    internal DisplayLayoutPlan.Binding[] Bind(string receiver, DisplayInfo[] displays, DisplayLayoutPlan.VirtualDisplay[] sources,
        DisplayLayoutPlan.Binding[] saved)
    {
        var existing = DisplayLayoutPlan.FollowDisplayIdentities(
            _assigned.Where(assignment => assignment.Receiver == receiver).Select(assignment => assignment.Binding),displays);
        var blocked = _assigned.Where(assignment => assignment.Receiver != receiver).Select(assignment => assignment.Binding).ToArray();
        var paths = blocked.Select(binding => binding.MonitorPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = sources.Where(source => !paths.Contains(source.MonitorPath)).ToArray();
        var connected = displays.Select(display => display.Connector).ToHashSet(StringComparer.Ordinal);
        var remembered = existing.Concat(saved.Where(binding => connected.Contains(binding.Connector) && !paths.Contains(binding.MonitorPath) &&
            existing.All(current => current.Connector != binding.Connector && !current.MonitorPath.Equals(binding.MonitorPath, StringComparison.OrdinalIgnoreCase))));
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
        _assigned.RemoveAll(assignment => assignment.Receiver == receiver);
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
        foreach(var target in WindowsDisplay.FindVirtualDisplays())
            if(target.MonitorId is { } identity&&!previous.Contains(identity))_owned.Add(identity);
    }

    internal void TrackPreviousBindings(IEnumerable<DisplayLayoutPlan.Binding> bindings)
        => _owned.UnionWith(bindings.Select(binding=>binding.MonitorPath));

    internal void TrackActiveDisplays()
        => _owned.UnionWith(WindowsDisplay.FindVirtualDisplays().Select(target=>target.MonitorId).OfType<string>());

    internal void Trim()
    {
        var claimed = _assigned.Select(assignment => assignment.Binding.MonitorPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var target in WindowsDisplay.FindVirtualDisplays())
        {
            if (target.MonitorId is not { } path || claimed.Contains(path) || !_owned.Contains(path)) continue;
            // Retain user's windows before disconnecting the released display from the desktop.
            WindowsDisplay.Recall(target);
            if (WindowsDisplay.DetachVirtualDisplay(target)) _owned.Remove(path);
        }
    }
}
