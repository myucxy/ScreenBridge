using System.Runtime.InteropServices;

namespace ScreenBridge;

enum HostDisplayState { On, Locked, Off, Suspended }

sealed class ReceiverPowerDelivery
{
    readonly Dictionary<string,(string Lease,HostDisplayState State,long Sent)> _confirmed=new(StringComparer.Ordinal);

    internal bool Begin(string address,string lease,HostDisplayState state,long now)
    {
        if(_confirmed.TryGetValue(address,out var last)&&last.Lease==lease&&last.State==state&&
            (state!=HostDisplayState.Off||now-last.Sent<20_000))return false;
        // A request may take effect even when its response times out. Reconcile the next state from scratch.
        Forget(address);
        return true;
    }

    internal void Confirm(string address,string lease,HostDisplayState state,long now,BoxStatus status)
    {
        if(state==HostDisplayState.Locked&&status.Outputs?.Any(output=>!output.Occupied&&
            output.PowerState is "waking" or "wake_failed")==true)return;
        _confirmed[address]=(lease,state,now);
    }

    internal void Forget(string address)=>_confirmed.Remove(address);
}

sealed class WindowsPower : IDisposable
{
    static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    const int WmPowerBroadcast = 0x0218;
    const int WmWtsSessionChange = 0x02B1;
    const int WtsConsoleConnect = 0x1;
    const int WtsConsoleDisconnect = 0x2;
    const int WtsRemoteConnect = 0x3;
    const int WtsRemoteDisconnect = 0x4;
    const int WtsSessionLock = 0x7;
    const int WtsSessionUnlock = 0x8;
    const uint NotifyForThisSession = 0;

    nint _notification;
    nint _sessionWindow;
    bool _suspended;
    bool _displayOff;
    bool _locked;
    bool _sessionDetached;
    bool _privacyCovered;
    int _wakeSequence;
    int _unlockSequence;

    internal bool Suspended => _suspended;
    internal bool Asleep => _suspended || _displayOff;
    internal bool Locked => _locked || _sessionDetached;
    internal bool PrivacyCovered => _privacyCovered;
    internal bool Covered => Locked || _privacyCovered;
    internal int WakeSequence => _wakeSequence;
    internal int UnlockSequence => _unlockSequence;

    internal HostDisplayState ReceiverState(bool followWindows) =>
        _suspended ? HostDisplayState.Suspended :
        followWindows && _displayOff ? HostDisplayState.Off :
        Covered ? HostDisplayState.Locked : HostDisplayState.On;

    internal bool SetPrivacyCovered(bool active)
    {
        if (_privacyCovered == active) return false;
        var wasCovered = Covered;
        _privacyCovered = active;
        if (wasCovered && !Covered) _unlockSequence++;
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterPowerSettingNotification(nint handle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    internal void Register(nint window)
    {
        Dispose();
        _notification = RegisterPowerSettingNotification(window, SessionDisplayStatus, 0);
        EnsureSessionNotification(window);
    }

    internal void EnsureSessionNotification(nint window)
    {
        if (window == 0 || _sessionWindow == window) return;
        if (_sessionWindow != 0)
        {
            WTSUnRegisterSessionNotification(_sessionWindow);
            _sessionWindow = 0;
        }
        if (WTSRegisterSessionNotification(window, NotifyForThisSession))
            _sessionWindow = window;
    }

    internal bool Process(Message message)
    {
        if (message.Msg == WmWtsSessionChange)
        {
            var beforeLocked = Locked;
            switch ((int)message.WParam)
            {
                case WtsSessionLock: _locked = true; break;
                case WtsSessionUnlock: _locked = false; break;
                case WtsConsoleDisconnect:
                case WtsRemoteDisconnect: _sessionDetached = true; break;
                case WtsConsoleConnect:
                case WtsRemoteConnect: _sessionDetached = false; break;
            }
            if (beforeLocked && !Covered) _unlockSequence++;
            return beforeLocked != Locked;
        }
        if (message.Msg != WmPowerBroadcast) return false;
        var before = Asleep;
        var beforeSuspended = _suspended;
        switch ((int)message.WParam)
        {
            case 0x0004: _suspended = true; break;
            case 0x0007:
            case 0x0012: _suspended = false; break;
            case 0x8013 when message.LParam != 0:
                if (Marshal.PtrToStructure<Guid>(message.LParam) == SessionDisplayStatus && Marshal.ReadInt32(message.LParam, 16) == 4)
                {
                    var state = Marshal.ReadInt32(message.LParam, 20);
                    if (state is >= 0 and <= 2) _displayOff = state == 0;
                }
                break;
        }
        if (before && !Asleep) _wakeSequence++;
        return before != Asleep || beforeSuspended != _suspended;
    }

    public void Dispose()
    {
        if (_notification != 0)
        {
            UnregisterPowerSettingNotification(_notification);
            _notification = 0;
        }
        if (_sessionWindow != 0)
        {
            WTSUnRegisterSessionNotification(_sessionWindow);
            _sessionWindow = 0;
        }
    }
}
