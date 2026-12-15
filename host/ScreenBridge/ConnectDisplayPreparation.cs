using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class ElevationConfirmationRequiredException(DesktopElevationPrompt prompt) : Exception(prompt.Message)
{
    internal DesktopElevationPrompt Prompt { get; } = prompt;
}

sealed record ConnectDisplayPreparation(string Reason, int Count, Mode[] Missing)
{
    internal static ConnectDisplayPreparation? Inspect(WindowsDisplay.DriverState state, int count, Mode[] desired,
        Func<bool> tryActivate, Func<int> capacity, Func<Mode[], Mode[]> missingModes)
    {
        if (state == WindowsDisplay.DriverState.Missing) return new("install", count, desired);
        if (DriverSetup.NeedsEnable(state, interactive: true)) return new("enable", count, desired);
        var expand = !tryActivate();
        // An inactive path cannot advertise modes yet. Give Windows time to attach it before
        // inferring a mode change from an empty (or incomplete) mode list.
        if (expand && capacity() >= count) return null;
        var missing = missingModes(desired);
        if (expand) return new("capacity", count, missing);
        return missing.Length == 0 ? null : new("modes", count, missing);
    }
}

// A confirmed retry must never authorize a different operation (for example, an install
// after the user only agreed to add a mode). Background recovery cannot consume an offer.
sealed class ConnectDisplayAuthorization
{
    ConnectDisplayPreparation? offered;

    internal async Task RunAsync(ConnectDisplayPreparation? request, bool allowElevation, bool confirmElevation, Func<CancellationToken, Task<bool>> idle,
        Func<ConnectDisplayPreparation, Task> setup, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var previous = offered;
        if (allowElevation) offered = null;
        if (request == null) return;
        if (!allowElevation) throw DriverSetup.PreparationRequired();
        if (!await idle(cancellation)) throw new InvalidOperationException(DisplayMaintenance.DisconnectMessage);
        cancellation.ThrowIfCancellationRequested();
        if (!confirmElevation)
        {
            offered = request;
            throw new ElevationConfirmationRequiredException(DesktopElevationPrompt.Create(request.Reason, request.Count, request.Missing, Current == "zh-CN"));
        }
        if (previous == null || previous.Reason != request.Reason || previous.Count != request.Count ||
            !previous.Missing.ToHashSet().SetEquals(request.Missing))
            throw new InvalidOperationException(Text("虚拟屏配置已变化，请重新点击连接。", "Virtual display requirements changed. Select Connect again."));
        await setup(request);
    }
}

sealed partial class MainWindow
{
    readonly ConnectDisplayAuthorization _connectAuthorization = new();

    static Mode[] ModesForConnection(BoxStatus status, ReceiverPreferences preferences, bool exact, DisplayInfo[] selected) =>
        exact || preferences.RequestedSplit(status) != null || selected.Any(d => d.RegionId != null)
            ? ExactVirtualModes(selected) : [];

    // Keep newly attached paths reserved through lease acquisition. A prompt, cancellation or failure
    // releases only unclaimed paths that this connection activated.
    async Task ConnectWithPreparation(BoxClient client, BoxStatus status, BoxInfo info, ReceiverPreferences preferences,
        bool confirmElevation, CancellationToken cancellation, Func<Task> connect)
    {
        var selected = preferences.Eligible(status);
        if (selected.Length == 0) throw new BoxRequestException("DISPLAY_CHANGED");
        var before = WindowsDisplay.FindVirtualDisplays(false).Select(d => d.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var allocation = _reservations.DeferCleanup();
        try
        {
            await PrepareConnectDisplays(_reservations.Required(status.DeviceId, selected.Length),
                ModesForConnection(status, preferences, info.ExactOutputModes, selected), PreferredMonitorPathsFor(status.DeviceId),
                allowElevation: true, confirmElevation, cancellation);
            await WithReceiverLease(client, info, cancellation, connect, shared: UseSharedLease(info, status));
        }
        finally { _reservations.TrackEnabled(before); }
    }

    async Task PrepareConnectDisplays(int needed, Mode[] desired, IReadOnlyList<string> preferredPaths,
        bool allowElevation, bool confirmElevation, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var state = WindowsDisplay.HasInstalledDriver() ? WindowsDisplay.DriverStatus() : WindowsDisplay.DriverState.Missing;
        if (!allowElevation && WindowsDisplay.VirtualPrimary()) throw WindowsDisplay.PrimaryUnavailable();

        ConnectDisplayPreparation? preparation;
        using (var attachment = state == WindowsDisplay.DriverState.Ready && _displaySession == null
            ? DisplayMaintenance.EnterAttachment() : null)
        {
            preparation = ConnectDisplayPreparation.Inspect(state, needed, desired, TryActivate,
                VirtualDisplaySetup.ConfiguredCapacity, MissingVirtualModes);
            if (preparation == null && WindowsDisplay.FindVirtualDisplays(false).Count < needed)
            {
                if (!allowElevation) throw new InvalidOperationException(Text("正在等待 Windows 启用虚拟屏。", "Waiting for Windows to activate the virtual displays."));
                await ConfigureVirtualDisplays(needed, cancellation, preferredPaths);
                var missing = MissingVirtualModes(desired);
                if (missing.Length > 0) preparation = new("modes", needed, missing);
            }
        }
        await _connectAuthorization.RunAsync(preparation, allowElevation, confirmElevation, CanPrepareForConnect, Setup, cancellation);
        if (preparation != null) MultiDisplay.InvalidateTopologyCache();
        cancellation.ThrowIfCancellationRequested();
        // Transition to the session guard before any plan edits, disconnections or lease claims.
        _displaySession ??= DisplayMaintenance.EnterSession();
        if (allowElevation) await WindowsDisplay.EnsurePhysicalPrimary();
        if (WindowsDisplay.FindVirtualDisplays(false).Count < needed)
        {
            await ConfigureVirtualDisplays(needed, cancellation, preferredPaths);
            await WindowsDisplay.EnsurePhysicalPrimary();
        }
        RequirePreparedModes(desired);

        bool TryActivate()
        {
            if (WindowsDisplay.FindVirtualDisplays(false).Count >= needed) return true;
            var ready = WindowsDisplay.TryEnableVirtualDisplays(needed, preferredPaths);
            MultiDisplay.InvalidateTopologyCache();
            return ready;
        }

        async Task Setup(ConnectDisplayPreparation request)
        {
            if (request.Reason == "install")
                await _setup.Prepare(extend: false, installDriver: true, cancellation, request.Count, request.Missing);
            else
                await DriverSetup.RequestVirtualDisplays(request.Count, request.Missing, enable: request.Reason == "enable", cancellation);
        }
    }
}
