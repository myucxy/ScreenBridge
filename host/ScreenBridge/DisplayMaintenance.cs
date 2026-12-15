using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

// A named handle exists while any host is starting/holding a session, including across UAC
// and different Windows logons. Publish our side before checking the other side, so a race
// can reject both operations but can never admit both. Windows drops handles on process exit.
static class DisplayMaintenance
{
    const string Sessions = @"Global\ScreenBridgeActiveDisplaySessions";
    const string Maintenance = @"Global\ScreenBridgeDisplayMaintenance";
    const string Attachments = @"Global\ScreenBridgeAttachingDisplayPaths";
    const string PendingSetup = @"Global\ScreenBridgePendingDisplaySetup";
    internal const int Busy = 7104;

    internal static EventWaitHandle? TryEnter(string own, params string[] exclusions) => TryEnter(own, false, exclusions);

    internal static EventWaitHandle? TryEnter(string own, bool exclusive, params string[] exclusions)
    {
        EventWaitHandle? held = null;
        try
        {
            held = new EventWaitHandle(false, EventResetMode.ManualReset, own, out var created);
            if ((!exclusive || created) && !exclusions.Any(InUse)) return held;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { }
        held?.Dispose();
        return null;
    }

    static bool InUse(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var active)) return false;
            active.Dispose();
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { return true; }
    }

    // Read-only pre-prompt check. ReserveSetup and the elevated writer both recheck atomically.
    internal static bool CanStartSetup() => !InUse(Sessions) && !InUse(Attachments) && !InUse(PendingSetup) && !InUse(Maintenance);

    // Maintenance writers also hold Global\ScreenBridgeVirtualDisplaySetup for serialization.
    internal static EventWaitHandle? TryEnterMaintenance() => TryEnter(Maintenance, Sessions, Attachments);
    // The caller holds this from the last idle check through UAC and helper exit. Keep it
    // separate from the writer handle: the elevated helper can run under a different logon.
    internal static EventWaitHandle ReserveSetup() => TryEnter(PendingSetup, true, Sessions, Attachments, Maintenance) ??
        throw new InvalidOperationException(DisconnectMessage);
    // A short, non-elevating path probe may coexist with streams, but never with a driver writer.
    internal static EventWaitHandle EnterAttachment() => EnterReader(Attachments);
    internal static EventWaitHandle EnterSession() => EnterReader(Sessions);
    static EventWaitHandle EnterReader(string name) => TryEnter(name, Maintenance, PendingSetup) ??
        throw new InvalidOperationException(Text("虚拟显示驱动正在维护，请稍后再连接。", "Virtual display maintenance in progress. Try connecting again shortly."));

    internal static string DisconnectMessage => Text("仍有串流或会话正在使用显示器。请先断开全部串流，再重试虚拟屏配置。",
        "Another stream or session is active. Disconnect all streams before configuring virtual displays.");
}

sealed partial class MainWindow
{
    EventWaitHandle? _displaySession;

    static bool ActiveState(string state) => state is "streaming" or "starting" or "placing" or "rendering_unverified" or "in_use" or "video_pairing";

    internal static bool CanChangeGpu(bool outputs, bool legacy, bool lease, IEnumerable<BoxStatus> inventories) =>
        !outputs && !legacy && !lease && !inventories.Any(s => s.StreamProfile != null || s.ExternalCast != null ||
            s.Usage is "busy" or "shared" or "owned" || ActiveState(s.State) ||
            s.Outputs?.Any(o => o.Occupied || o.StreamProfile != null || ActiveState(o.State)) == true);

    bool OutputsHeld => _outputControllers.Values.Any(c => c.Requested || c.HasRunningOutputs);
    bool LegacyHeld => _desiredConnection || _legacyCaptureOwner != null;
    bool LeaseHeld => _client?.HasLease == true || _pairedReceivers.Values.Any(c => c.HasLease);

    bool CanMaintainDisplays => _connectCancellation == null && StreamsIdle;
    bool StreamsIdle => CanChangeGpu(OutputsHeld, LegacyHeld, LeaseHeld,
        _box is null ? _inventories.Values : _inventories.Values.Append(_box));

    async Task<bool> CanPrepareForConnect(CancellationToken cancellation)
    {
        // The WinForms click owns _connectCancellation even before it owns a display session.
        if (_displaySession != null || OutputsHeld || LegacyHeld || LeaseHeld || !DisplayMaintenance.CanStartSetup()) return false;
        // A different PC may have acquired an unselected receiver since the last poll. Only
        // maintenance needs this extra refresh. Keep the last known state of offline receivers.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var online = _pairedReceivers.Where(pair => ReceiverOnline(pair.Key)).Select(pair => pair.Value).ToArray();
        try
        {
            await Task.WhenAll(online.Select(async client =>
            {
                var status = await ReadInventory(client, deadline.Token, cancellation);
                if (client == _client) _box = status;
            }));
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or BoxRequestException or OperationCanceledException or IOException)
        {
            throw new InvalidOperationException(Text("无法确认所有接收端均已空闲。请检查连接并刷新后重试。",
                "Could not verify that all receivers are idle. Check the connection, refresh and try again."), error);
        }
        cancellation.ThrowIfCancellationRequested();
        return StreamsIdle && _displaySession == null && DisplayMaintenance.CanStartSetup();
    }

    void ReleaseIdleDisplaySession()
    {
        if (_displaySession == null || _connectCancellation != null || OutputsHeld || LegacyHeld || LeaseHeld) return;
        _displaySession.Dispose();
        _displaySession = null;
    }

    void RequireDisplayIdle()
    {
        if (!CanMaintainDisplays) throw new InvalidOperationException(DisplayMaintenance.DisconnectMessage);
        ReleaseIdleDisplaySession();
    }
}
