using System.Runtime.InteropServices;

namespace ScreenBridge;

sealed class WindowsPower : IDisposable
{
    static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    nint _notification;
    bool _suspended;
    bool _displayOff;
    internal bool Asleep => _suspended || _displayOff;

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterPowerSettingNotification(nint handle);

    internal void Register(nint window)
    {
        Dispose();
        _notification = RegisterPowerSettingNotification(window, SessionDisplayStatus, 0);
    }

    internal bool Process(Message message)
    {
        if (message.Msg != 0x0218) return false;
        var before = Asleep;
        switch ((int)message.WParam)
        {
            case 0x0004: _suspended = true; break;
            case 0x0007:
            case 0x0012: _suspended = false; break;
            case 0x8013 when message.LParam != 0:
                if (Marshal.PtrToStructure<Guid>(message.LParam) == SessionDisplayStatus && Marshal.ReadInt32(message.LParam,16) == 4)
                {
                    var state = Marshal.ReadInt32(message.LParam,20);
                    if (state is >= 0 and <= 2) _displayOff = state == 0;
                }
                break;
        }
        return before != Asleep;
    }

    public void Dispose()
    {
        if (_notification == 0) return;
        UnregisterPowerSettingNotification(_notification);
        _notification = 0;
    }
}
