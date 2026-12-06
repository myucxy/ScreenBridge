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

    internal static void ApplyDarkScrollbars(Control control)
    {
        if(!control.IsHandleCreated||!OperatingSystem.IsWindowsVersionAtLeast(10,0,18362))return;
        try { SetWindowTheme(control.Handle,SystemInformation.HighContrast?null:"DarkMode_Explorer",null); }
        catch(EntryPointNotFoundException) { }
    }

    internal static float DpiStroke(int deviceDpi) => deviceDpi switch
    {
        >= 192 => 2f,
        >= 144 => 1.5f,
        _ => 1f
    };

    internal static (Size ClientSize, Size MinimumSize) ComputeClampedLayout(
        Rectangle workingArea,
        Size chromeSize,
        Size preferredClient,
        Size minimumWindow)
    {
        var maxWindowWidth=Math.Max(320,(int)Math.Floor(workingArea.Width*0.94));
        var maxWindowHeight=Math.Max(260,(int)Math.Floor(workingArea.Height*0.94));
        var clampedMin=new Size(
            Math.Min(minimumWindow.Width,maxWindowWidth),
            Math.Min(minimumWindow.Height,maxWindowHeight));
        var maxClientWidth=Math.Max(280,maxWindowWidth-Math.Max(0,chromeSize.Width));
        var maxClientHeight=Math.Max(220,maxWindowHeight-Math.Max(0,chromeSize.Height));
        var clampedClient=new Size(
            Math.Min(preferredClient.Width,maxClientWidth),
            Math.Min(preferredClient.Height,maxClientHeight));
        return (clampedClient,clampedMin);
    }

    internal static void ClampToWorkingArea(Form form,Control? anchor,Size logicalPreferredClient,Size logicalMinimumWindow,bool resizeToPreferred=false,bool clampLocation=true)
    {
        if(form.IsDisposed)return;
        var reference=anchor is { IsDisposed:false, IsHandleCreated:true } ? anchor : form;
        var work=Screen.FromControl(reference).WorkingArea;
        if(work.Width<=0||work.Height<=0)return;
        var chrome=form.IsHandleCreated
            ? new Size(Math.Max(0,form.Width-form.ClientSize.Width),Math.Max(0,form.Height-form.ClientSize.Height))
            : new Size(form.LogicalToDeviceUnits(16),form.LogicalToDeviceUnits(39));
        var preferred=resizeToPreferred
            ? new Size(form.LogicalToDeviceUnits(logicalPreferredClient.Width),form.LogicalToDeviceUnits(logicalPreferredClient.Height))
            : form.ClientSize;
        var minWindow=new Size(form.LogicalToDeviceUnits(logicalMinimumWindow.Width),form.LogicalToDeviceUnits(logicalMinimumWindow.Height));
        var (clampedClient,clampedMin)=ComputeClampedLayout(work,chrome,preferred,minWindow);
        if(form.MinimumSize!=clampedMin)form.MinimumSize=clampedMin;
        if(form.WindowState==FormWindowState.Normal&&form.ClientSize!=clampedClient)form.ClientSize=clampedClient;
        if(clampLocation&&form.Visible&&form.WindowState==FormWindowState.Normal)
        {
            var left=Math.Clamp(form.Left,work.Left,Math.Max(work.Left,work.Right-form.Width));
            var top=Math.Clamp(form.Top,work.Top,Math.Max(work.Top,work.Bottom-form.Height));
            if(form.Left!=left||form.Top!=top)form.Location=new Point(left,top);
        }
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

    [DllImport("uxtheme.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SetWindowTheme(nint hwnd,string? pszSubAppName,string? pszSubIdList);
}
