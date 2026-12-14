using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ScreenBridge.Receiver;

sealed class TouchOverlay(ReceiverAgent agent) : Form
{
    const int PointerUpdate = 0x0245, PointerDown = 0x0246, PointerUp = 0x0247, PointerCaptureChanged = 0x024C;
    const uint PointerCanceled = 0x8000, PointerTouch = 2, NoActivate = 0x0010;
    const long MoveCoalesceMs = 8;
    readonly Dictionary<int, Point> contacts = [];
    readonly Dictionary<uint, int> ids = [];
    readonly System.Windows.Forms.Timer moveFlush = new() { Interval = 8 };
    string? epoch, pendingCancel;
    bool movePending, moveFlushWired;
    long lastMoveTick;
    nint player;
    int playerPid, width, height;

    internal bool HasTarget => epoch is not null || pendingCancel is not null;

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var options = base.CreateParams;
            options.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return options;
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int X,Y,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct PointerInfo
    {
        public uint Type, Id, Frame, Flags;
        public nint Source, Target;
        public NativePoint Pixel, Himetric, RawPixel, RawHimetric;
        public uint Time, History;
        public int Input;
        public uint Keys;
        public ulong Counter;
        public uint Change;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window,out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(nint window,StringBuilder name,int capacity);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetClientRect(nint window,out NativeRect bounds);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetWindowRect(nint window,out NativeRect bounds);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool ClientToScreen(nint window,ref NativePoint point);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool IsWindowVisible(nint window);
    [return:MarshalAs(UnmanagedType.Bool)] delegate bool WindowVisitor(nint window,nint data);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool EnumWindows(WindowVisitor visitor,nint data);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetPointerInfo(uint pointerId,out PointerInfo info);
    [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPos(nint window,nint after,int x,int y,int w,int h,uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowStyle(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowStyle(nint window, int index, nint style);
    [DllImport("user32.dll")]
    static extern nint GetParent(nint window);
    [DllImport("user32.dll")]
    static extern nint SetParent(nint window, nint parent);

    internal void SetTarget(JsonElement details)
    {
        if (!details.TryGetProperty("touch_target",out var target) ||
            !target.TryGetProperty("player_pid",out var pid) || !pid.TryGetInt32(out var nextPid) || nextPid <= 0 ||
            !target.TryGetProperty("width",out var w) || !w.TryGetInt32(out var nextWidth) || nextWidth < 2 ||
            !target.TryGetProperty("height",out var h) || !h.TryGetInt32(out var nextHeight) || nextHeight < 2 ||
            !target.TryGetProperty("epoch",out var token) || token.GetString() is not { Length:32 } nextEpoch)
        {
            Suspend();
            epoch = null;
            return;
        }
        if (epoch == nextEpoch) return;
        Suspend();
        epoch = nextEpoch;
        playerPid = nextPid;
        width = nextWidth;
        height = nextHeight;
    }

    internal void Track()
    {
        if (pendingCancel is { } cancel && Send(cancel,true)) pendingCancel = null;
        if (epoch is null || pendingCancel is not null || !agent.Running) { Suspend(); return; }
        if (!TryGetVideoBounds(out var window,out var video)) { Suspend(); return; }
        if (player != window || Bounds != video)
        {
            Suspend();
            if (pendingCancel is not null) return;
            player = window;
            Bounds = video;
        }
        if (Visible) return;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        Opacity = 0.01;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = video;
        Show();
        SetWindowPos(Handle,new nint(-1),video.X,video.Y,video.Width,video.Height,NoActivate);
    }

    bool TryGetVideoBounds(out nint window,out Rectangle video)
    {
        window = GetForegroundWindow();
        video = default;
        NativePoint corner = default;
        if (!IsPlaybackWindow(window,playerPid) || !GetClientRect(window,out var area) ||
            area.Right < 2 || area.Bottom < 2 || !ClientToScreen(window,ref corner))
            return false;
        double scale = Math.Min((double)area.Right/width,(double)area.Bottom/height);
        int w = (int)Math.Round(width*scale), h = (int)Math.Round(height*scale);
        if (w < 2 || h < 2) return false;
        video = new Rectangle(corner.X+(area.Right-w)/2, corner.Y+(area.Bottom-h)/2,w,h);
        return true;
    }

    static bool IsPlaybackWindow(nint window,int pid)
    {
        if (window == 0 || GetWindowThreadProcessId(window,out uint owner) == 0 || owner != pid || !IsWindowVisible(window) || IsIconic(window)) return false;
        var name = new StringBuilder(64);
        if (GetClassName(window,name,name.Capacity) == 0) return false;
        return name.ToString() is "SDL_app" or "SDL_Window";
    }

    internal static nint FindPlaybackWindow(int pid)
    {
        if (pid <= 0) return 0;
        nint result = 0;
        EnumWindows((window, _) =>
        {
            if (!IsPlaybackWindow(window,pid)) return true;
            result = window;
            return false;
        },0);
        return result;
    }

    internal static bool IsWindowOnMonitor(nint playback, Rectangle targetMonitor, bool requireCoverage = true)
    {
        if (playback == 0 || !GetWindowRect(playback, out var actual)) return false;
        var w = actual.Right - actual.X;
        var h = actual.Bottom - actual.Y;
        if (w < 320 || h < 240) return false;
        if (requireCoverage && (w < targetMonitor.Width * 9 / 10 || h < targetMonitor.Height * 9 / 10))
            return false;
        var cx = actual.X + w / 2;
        var cy = actual.Y + h / 2;
        return cx >= targetMonitor.Left && cx < targetMonitor.Right &&
               cy >= targetMonitor.Top && cy < targetMonitor.Bottom;
    }

    internal static bool MoveWindowToMonitor(nint playback, Rectangle targetMonitor)
    {
        if (playback == 0 || !GetWindowRect(playback, out var actual)) return false;
        var w = Math.Max(320, actual.Right - actual.X);
        var h = Math.Max(240, actual.Bottom - actual.Y);
        var x = targetMonitor.Left + Math.Max(0, (targetMonitor.Width - w) / 2);
        var y = targetMonitor.Top + Math.Max(0, (targetMonitor.Height - h) / 2);
        const uint SwpNoSize = 0x0001, SwpShowWindow = 0x0040;
        SetWindowPos(playback, 0, x, y, 0, 0, NoActivate | SwpNoSize | SwpShowWindow);
        return IsWindowOnMonitor(playback, targetMonitor, requireCoverage: false);
    }

    internal static bool PlacePlaybackWindow(nint playback, int x, int y, int width, int height)
    {
        if (playback == 0 || width < 2 || height < 2) return false;
        const uint SwpShowWindow = 0x0040;
        SetWindowPos(playback, 0, x, y, width, height, NoActivate | SwpShowWindow);
        return IsWindowOnMonitor(playback, new Rectangle(x, y, width, height), requireCoverage: true);
    }

    internal static bool IsPlaybackInRegion(nint playback, nint surface, Rectangle target)
    {
        NativePoint clientOrigin = default;
        return playback != 0 && surface != 0 && GetParent(playback) == surface &&
            GetClientRect(playback, out var client) && ClientToScreen(playback, ref clientOrigin) &&
            GetWindowRect(playback, out var outer) &&
            new Rectangle(clientOrigin.X, clientOrigin.Y, client.Right, client.Bottom) == target &&
            Rectangle.FromLTRB(outer.X, outer.Y, outer.Right, outer.Bottom) == target;
    }

    internal static bool AttachPlaybackRegion(nint playback, nint surface, Rectangle target)
    {
        if (playback == 0 || surface == 0) return false;
        const int Style = -16;
        const long WindowDecorations = 0x00CF0000, Popup = 0x80000000, Child = 0x40000000;
        const uint FrameChanged = 0x0020, NoZOrder = 0x0004, HideWindow = 0x0080, KeepSizeAndPosition = 0x0003;
        // Native parent clipping keeps even a misbehaving SDL window inside its own region.
        if (!SetWindowPos(playback, 0, 0, 0, 0, 0, NoActivate | NoZOrder | KeepSizeAndPosition | HideWindow)) return false;
        var style = GetWindowStyle(playback, Style).ToInt64();
        SetWindowStyle(playback, Style, new nint((style & ~(WindowDecorations | Popup)) | Child));
        SetParent(playback, surface);
        return SetWindowPos(playback, 0, 0, 0, target.Width, target.Height, NoActivate | NoZOrder | FrameChanged) &&
            IsPlaybackInRegion(playback, surface, target);
    }

    internal static bool RevealPlaybackRegion(nint playback, nint surface, Rectangle target)
    {
        const uint KeepSizeAndPosition = 0x0003, NoZOrder = 0x0004, ShowWindow = 0x0040;
        return IsPlaybackInRegion(playback, surface, target) &&
            SetWindowPos(playback, 0, 0, 0, 0, 0, NoActivate | KeepSizeAndPosition | NoZOrder | ShowWindow) &&
            IsWindowVisible(playback) && IsPlaybackInRegion(playback, surface, target);
    }

    internal static bool IsPlaybackVisibleInRegion(nint playback, nint surface, Rectangle target) =>
        IsWindowVisible(playback) && !IsIconic(playback) && IsPlaybackInRegion(playback, surface, target);

    internal static bool RevealPlayback(nint standby,nint playback,bool keepCover)
    {
        bool activate = GetForegroundWindow() == standby;
        if (keepCover && !SetWindowPos(standby,playback,0,0,0,0,NoActivate|0x0001|0x0002)) return false;
        if (activate) SetForegroundWindow(playback);
        return true;
    }

    internal static void RaiseCover(nint standby) => SetWindowPos(standby,new nint(-1),0,0,0,0,NoActivate|0x0001|0x0002);

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) { message.Result = 3; return; } // MA_NOACTIVATE
        if (message.Msg == PointerCaptureChanged)
        {
            if (ids.ContainsKey((uint)(message.WParam.ToInt64() & 0xffff))) CancelContacts();
            return;
        }
        if (message.Msg is PointerDown or PointerUpdate or PointerUp)
        {
            var sourceId = (uint)(message.WParam.ToInt64() & 0xffff);
            if (epoch is null || pendingCancel is not null || !TryGetVideoBounds(out var window,out var video) || player != window || Bounds != video ||
                !GetPointerInfo(sourceId,out var info) || info.Type != PointerTouch || (info.Flags & PointerCanceled) != 0)
            {
                CancelContacts();
                return;
            }
            if (message.Msg != PointerUpdate)
            {
                // Flush any pending MOVE snapshot BEFORE mutating contacts/ids so the pre-transition position is preserved without duplicate sends.
                FlushPendingMove();
                if (pendingCancel is not null) return;
                lastMoveTick = 0;
            }
            if (message.Msg == PointerDown && !ids.ContainsKey(sourceId))
            {
                if (ids.Count >= 10) { CancelContacts(); return; }
                ids.Add(sourceId,Enumerable.Range(0,10).First(id => !ids.ContainsValue(id)));
            }
            if (!ids.TryGetValue(sourceId,out int contact)) return;
            var point = new Point(info.Pixel.X,info.Pixel.Y);
            if (message.Msg == PointerUp) { contacts.Remove(contact); ids.Remove(sourceId); }
            else if (video.Contains(point))
                contacts[contact] = new Point((int)(((long)(point.X-video.Left)*65535+(video.Width-1)/2)/(video.Width-1)),
                    (int)(((long)(point.Y-video.Top)*65535+(video.Height-1)/2)/(video.Height-1)));
            else { CancelContacts(); return; }
            if (message.Msg == PointerUpdate)
            {
                var now = Environment.TickCount64;
                if (lastMoveTick == 0 || now - lastMoveTick >= MoveCoalesceMs)
                {
                    ClearPendingMove();
                    lastMoveTick = now;
                    if (!Send(epoch,false)) CancelContacts(force:true);
                }
                else
                {
                    movePending = true;
                    EnsureMoveFlushTimer();
                    if (!moveFlush.Enabled) moveFlush.Start();
                }
            }
            else
            {
                if (!Send(epoch,false)) CancelContacts(force:true);
            }
            return;
        }
        base.WndProc(ref message);
    }

    void EnsureMoveFlushTimer()
    {
        if (moveFlushWired) return;
        moveFlushWired = true;
        moveFlush.Tick += (_, _) => FlushPendingMove();
    }

    void FlushPendingMove()
    {
        moveFlush.Stop();
        if (!movePending) return;
        movePending = false;
        if (epoch is not { } token || pendingCancel is not null || contacts.Count == 0) return;
        lastMoveTick = Environment.TickCount64;
        if (!Send(token, false)) CancelContacts(force: true);
    }

    void ClearPendingMove()
    {
        movePending = false;
        moveFlush.Stop();
    }

    bool Send(string token,bool canceled) => agent.QueueCommand(JsonSerializer.Serialize(new {
        epoch = token, canceled, contacts = canceled ? [] : contacts.Select(pair => new { id = pair.Key, x = pair.Value.X, y = pair.Value.Y }).ToArray()
    }));

    void CancelContacts(bool force = false)
    {
        ClearPendingMove();
        lastMoveTick = 0;
        if ((force || contacts.Count != 0) && epoch is { } token && !Send(token,true)) pendingCancel = token;
        contacts.Clear();
        ids.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) moveFlush.Dispose();
        base.Dispose(disposing);
    }

    internal void Suspend()
    {
        CancelContacts();
        player = 0;
        Hide();
    }
}
