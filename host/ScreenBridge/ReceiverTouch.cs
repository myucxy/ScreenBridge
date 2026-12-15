using System.Runtime.InteropServices;
using System.Text;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

internal sealed record ReceiverTouchContact(int Id, int X, int Y);
internal sealed record ReceiverTouchFrame(ReceiverTouchContact[] Contacts, bool Canceled = false);
internal sealed record ReceiverTouchBatch(string Epoch, ReceiverTouchFrame[]? Frames);

sealed partial class MainWindow
{
    CancellationTokenSource? _touchRun;
    BoxClient? _touchOwner;
    BoxClient? _touchErrorOwner;
    volatile bool _touchUserStopped;
    string? _touchError;
    readonly RoundedButton _touchAccess = new() { Name = "ReceiverTouchPermission", AutoSize = true, MinimumSize = new Size(0,36) };

    Control BuildReceiverTouchAccess()
    {
        _translate.Add(() => _touchAccess.Text = _touchRun is { IsCancellationRequested: false }
            ? Text("关闭接收端触控", "Stop receiver touch")
            : Text("允许当前接收端触控", "Allow touch for the current receiver"));
        _touchAccess.Click += async (_,_) => await ToggleReceiverTouch();
        return _touchAccess;
    }

    internal void StopDesktopTouch()
    {
        _touchUserStopped = true;
        _touchOwner = null;
        try { _touchRun?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task StartDesktopTouchAsync(BoxClient client, string[] expected, long? generation, CancellationToken cancellation)
    {
        if (_touchRun is { IsCancellationRequested: false })
            throw new InvalidOperationException(Text("另一台设备正使用触控，请先关闭。", "Stop touch on the other receiver first."));
        var address = client.Address.ToString();
        if (SelectedLayout == "mirror" || !_outputControllers.TryGetValue(address, out var controller))
            throw new InvalidOperationException(Text("请先连接扩展屏。", "Connect an extended display first."));
        var targets = controller.TouchOutputs();
        if (client.TouchLeaseId is not { } lease || targets.Length == 0)
            throw new InvalidOperationException(Text("请先以扩展模式连接一块接收端显示器。", "First connect one receiver display in extend mode."));
        var receiverInfo = await client.Info(cancellation);
        if (!receiverInfo.TouchReturn)
            throw new InvalidOperationException(Text("当前接收端版本没有触控回传。", "The current receiver version has no touch return."));
        if (!await controller.VerifyTouchCapturesAsync(targets,cancellation)) throw new BoxRequestException("DISPLAY_CHANGED");
        var current = await client.Status(cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (_touchRun is { IsCancellationRequested:false } || SelectedLayout=="mirror" || _windowsPower.Covered || _windowsPower.Asleep ||
            current.HostDisplay is "locked" or "off" or "suspended" || _outputControllers.GetValueOrDefault(address)!=controller ||
            current.DisplayGeneration != generation || client.TouchLeaseId != lease || _pairedReceivers.GetValueOrDefault(address) != client ||
            !ReceiverTouchPolicy.Mapped(receiverInfo.Platform,current.Displays??[current.Display],expected) ||
            !targets.Select(t=>t.Connector).SequenceEqual(expected) || !controller.TouchOutputs().SequenceEqual(targets) ||
            targets.Any(t => current.Outputs?.Any(o => o.Connector == t.Connector && !o.Occupied && ReceiverTouchPolicy.Ready(receiverInfo.Platform,o.State) && string.IsNullOrEmpty(o.LastError)) != true))
            throw new BoxRequestException("DISPLAY_CHANGED");
        _touchError = null;
        _touchErrorOwner = null;
        _touchUserStopped = false;
        var stop = new CancellationTokenSource();
        _touchRun = stop;
        _touchOwner = client;
        _touchAccess.Text = Text("关闭接收端触控", "Stop receiver touch");
        _ = RunTouchSessionAsync(client, controller, lease, targets, receiverInfo.TouchStream, stop);
    }

    async Task RunTouchSessionAsync(BoxClient client, MultiDisplay controller, string lease, MultiDisplay.TouchRoute[] targets, bool useStream, CancellationTokenSource stop)
    {
        try
        {
            await Task.WhenAll(targets.Select(target => RunTouchOutput(client, controller, lease, targets, target, useStream, stop)));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_touchRun,stop) && !_touchUserStopped && error is not OperationCanceledException)
            {
                _touchErrorOwner = client;
                _touchError = error is HttpRequestException
                    ? Text("触控回传已中断，请检查网络连接。", "Touch return stopped. Check the network connection.")
                    : error.Message;
                if (!IsDisposed) SetStatus(() => _touchError);
            }
        }
        finally
        {
            if (ReferenceEquals(_touchRun, stop)) { _touchRun = null; _touchOwner = null; }
            stop.Dispose();
            if (!IsDisposed) _touchAccess.Text = Text("允许当前接收端触控", "Allow touch for the current receiver");
        }
    }

    async Task ToggleReceiverTouch(bool confirmed = false)
    {
        if (_touchRun is { } active) { active.Cancel(); return; }
        if (_windowsPower.Covered || _windowsPower.Asleep) return;
        var controller = _multi;
        var targets = controller.TouchOutputs();
        if (_client is not { } client || client.TouchLeaseId is not { } lease || targets.Length == 0)
        {
            if (confirmed) throw new InvalidOperationException(Text("请先以扩展模式连接一块接收端显示器。", "First connect one receiver display in extend mode."));
            MessageBox.Show(this, Text("请先以扩展模式连接一块接收端显示器。", "First connect one receiver display in extend mode."), Text("触控回传", "Touch return"));
            return;
        }
        if (!confirmed && MessageBox.Show(this,
            Text($"允许 {client.Address} 在本次连接中操作对应的扩展屏？", $"Allow {client.Address} to control its extended displays for this connection?"),
            Text("触控回传", "Touch return"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        var stop = new CancellationTokenSource();
        _touchRun = stop;
        _touchOwner = client;
        _touchAccess.Text = Text("关闭接收端触控", "Stop receiver touch");
        try
        {
            var receiverInfo = await client.Info(stop.Token);
            if (!receiverInfo.TouchReturn)
            {
                if (confirmed) SetStatus(() => Text("当前接收端版本没有触控回传。", "The current receiver version has no touch return."));
                else MessageBox.Show(this, Text("当前接收端版本没有触控回传。", "The current receiver version has no touch return."), Text("触控回传", "Touch return"));
                return;
            }
            if (!await controller.VerifyTouchCapturesAsync(targets,stop.Token) || !controller.TouchOutputs().SequenceEqual(targets))
                throw new BoxRequestException("DISPLAY_CHANGED");
            await Task.WhenAll(targets.Select(target => RunTouchOutput(client, controller, lease, targets, target, receiverInfo.TouchStream, stop)));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException or System.Text.Json.JsonException) { }
        finally
        {
            if (ReferenceEquals(_touchRun, stop)) { _touchRun = null; _touchOwner = null; }
            stop.Dispose();
            if (!IsDisposed) _touchAccess.Text = Text("允许当前接收端触控", "Allow touch for the current receiver");
        }
    }

    async Task RunTouchOutput(BoxClient client, MultiDisplay controller, string lease, MultiDisplay.TouchRoute[] targets, MultiDisplay.TouchRoute target, bool useStream, CancellationTokenSource stop)
    {
        using var injection = new ReceiverTouchInjector();
        try { await ReceiveTouch(); }
        finally { stop.Cancel(); }

        async Task ReceiveTouch()
        {
            string? epoch = null;
            bool HandleBatch(ReceiverTouchBatch batch)
            {
                if (!StillAuthorized()) return false;
                if (epoch != batch.Epoch) { injection.Reset(); epoch = batch.Epoch; }
                if (batch.Frames is not { } frames) return true;
                if (frames.Length > 32)
                {
                    SetStatus(() => Text("触控已停止，接收端返回了过多触点帧。", "Touch stopped because the receiver sent too many frames."));
                    return false;
                }
                foreach (var frame in frames)
                {
                    if (frame?.Canceled == true) { injection.Reset(); continue; }
                    if (!injection.Submit(frame?.Contacts, target.Target.Bounds))
                    {
                        SetStatus(() => Text("触控已停止，Windows 无法注入触点。", "Touch stopped because Windows rejected the contacts."));
                        return false;
                    }
                }
                return true;
            }

            while (StillAuthorized())
            {
                if (useStream)
                {
                    var keepRunning = true;
                    try
                    {
                        await foreach (var streamBatch in client.StreamTouchAsync(target.Connector, target.Port, lease, stop.Token))
                        {
                            keepRunning = HandleBatch(streamBatch);
                            if (!keepRunning) break;
                        }
                    }
                    catch (BoxRequestException error) when (error.Code is "UNKNOWN_ENDPOINT" or "HTTP 404")
                    {
                        // Older receiver without streaming touch support: fall back seamlessly to long-poll.
                        useStream = false;
                        continue;
                    }
                    catch (BoxRequestException error) when (error.Code is "TOUCH_NOT_READY" or "TOUCH_POLL_BUSY")
                    {
                        injection.Reset();
                        epoch = null;
                        await Task.Delay(250, stop.Token);
                        continue;
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                    {
                        // Stream read heartbeat timeout: reset gesture and re-establish cleanly.
                        injection.Reset();
                        epoch = null;
                        await Task.Delay(150, stop.Token);
                        continue;
                    }
                    if (!keepRunning) break;
                    injection.Reset();
                    epoch = null;
                    await Task.Delay(150, stop.Token);
                    continue;
                }

                ReceiverTouchBatch batch;
                try { batch = await client.PollTouch(target.Connector, target.Port, lease, stop.Token); }
                catch (BoxRequestException error) when (error.Code is "TOUCH_NOT_READY" or "TOUCH_POLL_BUSY")
                {
                    injection.Reset();
                    epoch = null;
                    await Task.Delay(250, stop.Token);
                    continue;
                }
                if (!HandleBatch(batch)) break;
            }
        }

        bool StillAuthorized() => !IsDisposed && !stop.IsCancellationRequested && !_windowsPower.Covered && !_windowsPower.Asleep && SelectedLayout!="mirror" &&
            _touchOwner == client && ReferenceEquals(_touchRun, stop) && _pairedReceivers.GetValueOrDefault(client.Address.ToString()) == client &&
            client.TouchLeaseId == lease && controller.TouchOutputs().SequenceEqual(targets) && ReceiverTouchInjector.OnDefaultDesktop();
    }
}

internal sealed class ReceiverTouchInjector : IDisposable
{
    const uint Touch = 2, InRange = 2, InContact = 4, Canceled = 0x8000, Down = 0x10000, Update = 0x20000, Up = 0x40000;
    const int Capacity = 10;
    nint _device;
    Dictionary<int, Point> _active = [];

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X,Y; internal NativePoint(Point point) { X=point.X; Y=point.Y; } }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct PointerInfo
    {
        public uint Type, Id, Frame, Flags;
        public nint Source, Target;
        public NativePoint Pixel, Himetric, RawPixel, RawHimetric;
        public uint Timestamp, History;
        public int Input;
        public uint Keys;
        public ulong PerformanceCount;
        public uint ButtonChange;
    }
    [StructLayout(LayoutKind.Sequential)] struct TouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask;
        public NativeRect Area, RawArea;
        public uint Orientation, Pressure;
    }
    [StructLayout(LayoutKind.Sequential)] struct PointerTypeInfo { public uint Type; public TouchInfo Touch; }

    [DllImport("user32.dll",SetLastError=true)] static extern nint CreateSyntheticPointerDevice(uint type,uint count,uint feedback);
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool InjectSyntheticPointerInput(nint device,[In] PointerTypeInfo[] frames,uint count);
    [DllImport("user32.dll")] static extern void DestroySyntheticPointerDevice(nint device);
    [DllImport("user32.dll")] static extern nint OpenInputDesktop(uint flags,[MarshalAs(UnmanagedType.Bool)] bool inherit,uint access);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetUserObjectInformation(nint handle,int index,StringBuilder value,int bytes,out uint needed);

    internal static bool OnDefaultDesktop()
    {
        var desktop = OpenInputDesktop(0,false,1);
        if (desktop == 0) return false;
        try
        {
            var name = new StringBuilder(64);
            return GetUserObjectInformation(desktop,2,name,name.Capacity * 2,out _) && name.ToString() == "Default";
        }
        finally { CloseDesktop(desktop); }
    }

    internal bool Submit(ReceiverTouchContact[]? frame,Rectangle bounds)
    {
        if (frame is null || frame.Length > Capacity) return false;
        var next = new Dictionary<int, Point>(frame.Length);
        foreach (var contact in frame)
        {
            if (contact is null || contact.Id is <0 or >31 || contact.X is <0 or >65535 || contact.Y is <0 or >65535 ||
                !next.TryAdd(contact.Id,Map(bounds,contact.X,contact.Y))) return false;
        }
        var events = new List<PointerTypeInfo>(Capacity);
        foreach (var (id, previous) in _active)
            events.Add(next.TryGetValue(id,out var current) ? Event(id,current,InRange|InContact|Update) : Event(id,previous,Up));
        foreach (var (id, point) in next)
            if (!_active.ContainsKey(id)) events.Add(Event(id,point,InRange|InContact|Down));
        if (events.Count == 0) return true;
        if (events.Count > Capacity) return false;
        try
        {
            if (_device == 0) _device = CreateSyntheticPointerDevice(Touch,Capacity,3);
            if (_device == 0 || !InjectSyntheticPointerInput(_device,[..events],(uint)events.Count)) return false;
        }
        catch (EntryPointNotFoundException) { return false; }
        _active = next;
        return true;
    }

    internal static Point Map(Rectangle bounds,int x,int y) => new(
        bounds.Left + (int)(((long)x * (bounds.Width - 1) + 32767) / 65535),
        bounds.Top + (int)(((long)y * (bounds.Height - 1) + 32767) / 65535));

    static PointerTypeInfo Event(int id,Point point,uint flags) => new()
    {
        Type = Touch,
        Touch = new TouchInfo { Pointer = new PointerInfo { Type = Touch, Id = (uint)id + 1, Flags = flags, Pixel = new NativePoint(point) } }
    };

    internal void Reset()
    {
        if (_device != 0)
        {
            if (_active.Count != 0) InjectSyntheticPointerInput(_device,_active.Select(touch => Event(touch.Key,touch.Value,Up|Canceled)).ToArray(),(uint)_active.Count);
            DestroySyntheticPointerDevice(_device);
            _device = 0;
        }
        _active.Clear();
    }

    public void Dispose() => Reset();
}
