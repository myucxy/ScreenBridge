using System.Runtime.InteropServices;

namespace ScreenBridge;

static class WindowChrome
{
    const int LegacyDarkMode=19, DarkMode=20, CornerPreference=33, BorderColor=34, CaptionColor=35, TextColor=36;
    const int DefaultColor=unchecked((int)0xffffffff);

    internal static void Apply(Form window)
    {
        if(!window.IsHandleCreated||!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763))return;
        var native=window.Handle;
        var contrast=SystemInformation.HighContrast;
        if(!Set(native,DarkMode,contrast?0:1))Set(native,LegacyDarkMode,contrast?0:1);
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,22000))return;
        Set(native,CornerPreference,contrast?0:2);
        Set(native,BorderColor,contrast?DefaultColor:ColorRef(ScreenBridgeTheme.Border));
        Set(native,CaptionColor,contrast?DefaultColor:ColorRef(ScreenBridgeTheme.Background));
        Set(native,TextColor,contrast?DefaultColor:ColorRef(ScreenBridgeTheme.Ink));
    }

    internal static bool IsDark(Form window)
    {
        if(!window.IsHandleCreated||!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763))return false;
        return DwmGetWindowAttribute(window.Handle,DarkMode,out var value,sizeof(int))>=0&&value!=0||
            DwmGetWindowAttribute(window.Handle,LegacyDarkMode,out value,sizeof(int))>=0&&value!=0;
    }

    static bool Set(nint window,int attribute,int value)=>DwmSetWindowAttribute(window,attribute,in value,sizeof(int))>=0;
    static int ColorRef(Color color)=>color.R|color.G<<8|color.B<<16;

    [DllImport("dwmapi.dll",ExactSpelling=true)]
    static extern int DwmSetWindowAttribute(nint window,int attribute,in int value,int size);

    [DllImport("dwmapi.dll",ExactSpelling=true)]
    static extern int DwmGetWindowAttribute(nint window,int attribute,out int value,int size);
}
