using System.Runtime.InteropServices;
using System.Diagnostics;
using Microsoft.Win32;

namespace ScreenBridge;

static class WindowsDisplay
{
    [StructLayout(LayoutKind.Sequential, Pack=4)]
    struct PathTarget { public long Adapter; public uint Id, Mode, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, ScanLine, Available, Status; }
    [StructLayout(LayoutKind.Sequential, Pack=4)]
    struct DisplayPath
    {
        public uint SourceAdapterLow, SourceAdapterHigh, SourceId, SourceMode, SourceStatus;
        public PathTarget Target;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential, Pack=4, CharSet=CharSet.Unicode)]
    struct TargetName
    {
        public uint Type, Size;
        public long Adapter;
        public uint Id, Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string MonitorPath;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Device
    {
        public int Size;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Caption;
        public int Flags;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Key;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string DeviceName;
        public ushort SpecVersion,DriverVersion,Size,Extra;public uint Fields;
        public int X,Y;public uint Orientation,FixedOutput;public short Color,Duplex,YResolution,TTOption,Collate;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string FormName;
        public ushort LogPixels;public uint BitsPerPel, Width,Height,Flags,Frequency,ICMMethod,ICMIntent,MediaType,DitherType,Reserved1,Reserved2,PanningWidth,PanningHeight;
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern bool EnumDisplayDevices(string? device,uint index,ref Device output,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern bool EnumDisplaySettings(string device,int index,ref DevMode output);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int ChangeDisplaySettingsEx(string device,ref DevMode mode,IntPtr hwnd,uint flags,IntPtr parameters);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int ChangeDisplaySettingsEx(string? device,IntPtr mode,IntPtr hwnd,uint flags,IntPtr parameters);
    [DllImport("user32.dll")]static extern int SetDisplayConfig(uint pathCount,IntPtr paths,uint modeCount,IntPtr modes,uint flags);
    [DllImport("user32.dll")]static extern int GetDisplayConfigBufferSizes(uint flags,out uint paths,out uint modes);
    [DllImport("user32.dll")]static extern int QueryDisplayConfig(uint flags,ref uint paths,[Out] DisplayPath[] pathData,ref uint modes,IntPtr modeData,IntPtr topology);
    [DllImport("user32.dll")]static extern int SetDisplayConfig(uint pathCount,[In] DisplayPath[] paths,uint modeCount,IntPtr modes,uint flags);
    [DllImport("user32.dll")]static extern int DisplayConfigGetDeviceInfo(ref TargetName target);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]static extern uint CM_Locate_DevNodeW(out uint device,string deviceId,uint flags);
    [DllImport("user32.dll")]static extern bool EnumWindows(EnumWindow callback,IntPtr parameter);
    delegate bool EnumWindow(IntPtr hwnd,IntPtr parameter);
    [DllImport("user32.dll")]static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")]static extern bool ShowWindow(IntPtr hwnd,int command);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetClassName(IntPtr hwnd,System.Text.StringBuilder text,int maxCount);
    [DllImport("user32.dll")]static extern int GetWindowLong(IntPtr hwnd,int index);
    [DllImport("dwmapi.dll")]static extern int DwmGetWindowAttribute(IntPtr hwnd,int attribute,out int value,int size);
    [DllImport("user32.dll")]static extern bool GetWindowRect(IntPtr hwnd,out Rect rect);
    [DllImport("user32.dll")]static extern bool SetWindowPos(IntPtr hwnd,IntPtr insertAfter,int x,int y,int w,int h,uint flags);
    [StructLayout(LayoutKind.Sequential)]struct Rect { public int Left,Top,Right,Bottom; }
    public sealed record Target(string Name,string Id,string Caption,Rectangle Bounds,string? MonitorId);
    static DevMode EmptyMode()=>new(){Size=(ushort)Marshal.SizeOf<DevMode>()};
    static IEnumerable<Device> VirtualDevices()
    {
        for(uint index=0;;index++)
        {
            var device=new Device{Size=Marshal.SizeOf<Device>()};if(!EnumDisplayDevices(null,index,ref device,0))break;
            if(IsWyseDriver(device.Id,device.Caption))yield return device;
        }
    }

    static bool IsWyseDriver(string id, string caption) => id.Equals(@"Root\MttVDD",StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"Root\MttVDD\",StringComparison.OrdinalIgnoreCase) || caption.Equals("Virtual Display Driver",StringComparison.OrdinalIgnoreCase);

    public static bool DriverPresent()=>HasInstalledDriver();

    public static bool HasInstalledDriver()
        => InstalledDriverDevices().Any();

    internal static IEnumerable<string> InstalledDriverDevices()
    {
        using var root=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
        if(root is null)yield break;
        foreach(var name in root.GetSubKeyNames())
        {
            using var node=root.OpenSubKey(name);
            if(node?.GetValue("HardwareID") is string[] ids && ids.Any(id=>IsWyseDriver(id,""))&&
                CM_Locate_DevNodeW(out _,@"ROOT\DISPLAY\"+name,0)==0)yield return @"ROOT\DISPLAY\"+name;
        }
    }

    public static Target? Find()
    {
        var candidates=FindVirtualDisplays();
        return candidates.Count==1?candidates[0]:null;
    }

    public static IReadOnlyList<Target> FindVirtualDisplays()
    {
        var candidates=new List<Target>();
        foreach(var device in VirtualDevices())
        {
            if((device.Flags&1)==0||(device.Flags&4)!=0)continue;
            var screen=Screen.AllScreens.SingleOrDefault(s=>s.DeviceName==device.Name&&!s.Primary);
            if(screen!=null)candidates.Add(new(device.Name,device.Id,device.Caption,screen.Bounds,MonitorId(device.Name)));
        }
        return candidates;
    }

    public static string? PrimaryMonitorId()=>Screen.PrimaryScreen is { } screen?MonitorId(screen.DeviceName):null;

    static string? MonitorId(string displayName)
    {
        var monitor=new Device{Size=Marshal.SizeOf<Device>()};
        const uint deviceInterfaceName=1;
        return EnumDisplayDevices(displayName,0,ref monitor,deviceInterfaceName)&&!string.IsNullOrWhiteSpace(monitor.Id)
            ? monitor.Id : null;
    }

    internal static bool TryDetachSecondary()
    {
        var target=Find();
        return target is not null && DetachVirtualDisplay(target);
    }

    internal static bool DetachVirtualDisplay(Target target)
    {
        var live = FindVirtualDisplays().FirstOrDefault(screen =>
            (!string.IsNullOrWhiteSpace(target.MonitorId) && StringComparer.OrdinalIgnoreCase.Equals(screen.MonitorId, target.MonitorId)) ||
            StringComparer.OrdinalIgnoreCase.Equals(screen.Name, target.Name));
        if (live is null) return false;
        var mode=EmptyMode();
        mode.Fields=0x20|0x80000|0x100000;
        const uint updateRegistryAndStage=0x10000001;
        return ChangeDisplaySettingsEx(live.Name,ref mode,IntPtr.Zero,updateRegistryAndStage,IntPtr.Zero)==0&&
            ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero)==0 &&
            FindVirtualDisplays().All(screen=>screen.MonitorId!=live.MonitorId);
    }

    public static bool TryEnableSecondary()
    {
        var devices=VirtualDevices().ToArray();
        var screens=Screen.AllScreens;
        if(!DriverPresent()||screens.Length!=1||!screens[0].Primary)return false;
        if(devices.Length==0)return TryExtendKnownTopology();
        if(devices.Length!=1||(devices[0].Flags&5)!=0)return false;

        var device=devices[0];
        var preferred=EmptyMode();
        bool found=false;
        for(int index=0;;index++)
        {
            var mode=EmptyMode();
            if(!EnumDisplaySettings(device.Name,index,ref mode))break;
            if(mode.Width!=1920 || mode.Height!=1080 || mode.Frequency!=60 || mode.BitsPerPel<24)continue;
            preferred=mode;found=true;break;
        }
        if(!found)return TryExtendKnownTopology();
        preferred.X=screens[0].Bounds.Right;
        preferred.Y=screens[0].Bounds.Top;
        preferred.Fields=0x20|0x80000|0x100000|0x400000;
        if(ChangeDisplaySettingsEx(device.Name,ref preferred,IntPtr.Zero,2,IntPtr.Zero)!=0)return TryExtendKnownTopology();
        const uint updateRegistryAndStage=0x10000001;
        if(ChangeDisplaySettingsEx(device.Name,ref preferred,IntPtr.Zero,updateRegistryAndStage,IntPtr.Zero)!=0)return TryExtendKnownTopology();
        if(ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero)==0 && Find() is not null)return true;

        preferred.Width=preferred.Height=0;
        preferred.Fields=0x20|0x80000|0x100000;
        ChangeDisplaySettingsEx(device.Name,ref preferred,IntPtr.Zero,updateRegistryAndStage,IntPtr.Zero);
        ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero);
        return TryExtendKnownTopology();
    }

    internal static bool TryEnableVirtualDisplays(int count)
    {
        if (FindVirtualDisplays().Count >= count) return true;
        if (!DriverPresent() || Screen.PrimaryScreen is not { } primary) return false;
        if (TryActivateConfiguredPaths(count)) return true;
        var devices = VirtualDevices().Where(device => (device.Flags & 5) == 0).ToArray();
        var x = Screen.AllScreens.Max(screen => screen.Bounds.Right);
        var staged = new List<Device>();
        const uint tested = 2, updateRegistryAndStage = 0x10000001;
        foreach (var device in devices)
        {
            var mode = EmptyMode();
            if ((!EnumDisplaySettings(device.Name, -2, ref mode) || mode.Width == 0 || mode.Height == 0) &&
                !EnumDisplaySettings(device.Name, 0, ref mode)) continue;
            mode.X = x;
            mode.Y = primary.Bounds.Top;
            mode.Fields = 0x20 | 0x80000 | 0x100000 | 0x400000;
            if (ChangeDisplaySettingsEx(device.Name, ref mode, IntPtr.Zero, tested, IntPtr.Zero) != 0) continue;
            if (ChangeDisplaySettingsEx(device.Name, ref mode, IntPtr.Zero, updateRegistryAndStage, IntPtr.Zero) != 0) continue;
            staged.Add(device);
            x += (int)mode.Width;
            if (staged.Count + FindVirtualDisplays().Count >= count) break;
        }
        if (staged.Count > 0 && ChangeDisplaySettingsEx(null, IntPtr.Zero, 0, 0, IntPtr.Zero) != 0)
        {
            foreach (var device in staged)
            {
                var restore = EmptyMode();
                restore.Fields = 0x20 | 0x80000 | 0x100000;
                ChangeDisplaySettingsEx(device.Name, ref restore, IntPtr.Zero, updateRegistryAndStage, IntPtr.Zero);
            }
            ChangeDisplaySettingsEx(null, IntPtr.Zero, 0, 0, IntPtr.Zero);
        }
        if (FindVirtualDisplays().Count >= count) return true;
        TryExtendKnownTopology(allowDisplaySwitch:true);
        return FindVirtualDisplays().Count >= count;
    }

    static bool TryActivateConfiguredPaths(int count)
    {
        const uint allPaths=1, invalidMode=uint.MaxValue;
        const int insufficientBuffer=122;
        DisplayPath[] entries=[];
        for(var attempt=0;attempt<3;attempt++)
        {
            if(GetDisplayConfigBufferSizes(allPaths,out var pathCount,out var modeCount)!=0 || pathCount==0)return false;
            var paths=new DisplayPath[pathCount];
            var modes=Marshal.AllocHGlobal(checked((int)Math.Max(1,modeCount)*64));
            try
            {
                var status=QueryDisplayConfig(allPaths,ref pathCount,paths,ref modeCount,modes,0);
                if(status==insufficientBuffer)continue;
                if(status!=0)return false;
                entries=paths.Take((int)pathCount).ToArray();
                break;
            }
            finally {Marshal.FreeHGlobal(modes);}
        }
        if(entries.Length==0)return false;
        var active=entries.Where(path=>(path.Flags&1)!=0).ToList();
        if(active.Count==0)return false;
        var needed=count-FindVirtualDisplays().Count;
        var assigned=0;
        foreach(var path in entries.Where(path=>(path.Flags&1)==0&&path.Target.Available!=0))
        {
            if(active.Any(existing=>existing.Target.Adapter==path.Target.Adapter&&existing.Target.Id==path.Target.Id ||
                existing.SourceAdapterLow==path.SourceAdapterLow&&existing.SourceAdapterHigh==path.SourceAdapterHigh&&existing.SourceId==path.SourceId))continue;
            var monitor=new TargetName{Type=2,Size=(uint)Marshal.SizeOf<TargetName>(),Adapter=path.Target.Adapter,Id=path.Target.Id};
            if(DisplayConfigGetDeviceInfo(ref monitor)!=0||!monitor.MonitorPath.StartsWith(@"\\?\DISPLAY#MTT1337#",StringComparison.OrdinalIgnoreCase))continue;
            var enabled=path;
            enabled.Flags=1;
            active.Add(enabled);
            if(++assigned>=needed)break;
        }
        if(assigned!=needed)return false;
        var requested=active.Select(path=>{path.SourceMode=invalidMode;path.Target.Mode=invalidMode;return path;}).ToArray();
        const uint supplied=0x20, validate=0x40, apply=0x80, save=0x200, allowChanges=0x400;
        if(SetDisplayConfig((uint)requested.Length,requested,0,0,supplied|validate|allowChanges)!=0)return false;
        return SetDisplayConfig((uint)requested.Length,requested,0,0,supplied|apply|save|allowChanges)==0 && FindVirtualDisplays().Count>=count;
    }

    static bool TryExtendKnownTopology(bool allowDisplaySwitch=false)
    {
        const uint topologyExtend=0x4, validate=0x40, apply=0x80;
        for(uint index=0;;index++)
        {
            var adapter=new Device{Size=Marshal.SizeOf<Device>()};
            if(!EnumDisplayDevices(null,index,ref adapter,0))break;
            if(IsWyseDriver(adapter.Id,adapter.Caption)||(adapter.Flags&4)!=0)continue;
            for(uint monitorIndex=0;;monitorIndex++)
            {
                var monitor=new Device{Size=Marshal.SizeOf<Device>()};
                if(!EnumDisplayDevices(adapter.Name,monitorIndex,ref monitor,0))break;
                if((monitor.Flags&1)!=0)return false;
            }
        }
        var extended = SetDisplayConfig(0,IntPtr.Zero,0,IntPtr.Zero,topologyExtend|validate)==0&&
            SetDisplayConfig(0,IntPtr.Zero,0,IntPtr.Zero,topologyExtend|apply)==0;
        if (!allowDisplaySwitch) return extended && Find() is not null;
        if (Screen.AllScreens.Length!=1 || !Screen.AllScreens[0].Primary) return extended;
        var displaySwitch = Path.Combine(Environment.SystemDirectory,"DisplaySwitch.exe");
        if (!File.Exists(displaySwitch)) return extended;
        using var process = Process.Start(new ProcessStartInfo(displaySwitch) { UseShellExecute=false, CreateNoWindow=true, Arguments="/extend" });
        return process is not null;
    }
    public static Mode[] Modes(Target target)
    {
        var result=new HashSet<Mode>();for(int index=0;;index++){var mode=EmptyMode();if(!EnumDisplaySettings(target.Name,index,ref mode))break;if(mode.BitsPerPel>=24) result.Add(new((int)mode.Width,(int)mode.Height,mode.Frequency));}return result.ToArray();
    }
    public static Mode Current(Target target){var mode=EmptyMode();if(!EnumDisplaySettings(target.Name,-1,ref mode))throw new InvalidOperationException(UiLanguage.Text("无法读取 Windows 副屏模式。", "Could not read the Windows virtual display mode."));return new((int)mode.Width,(int)mode.Height,mode.Frequency);}
    public static void Apply(Target target,Profile profile)
    {
        var mode=EmptyMode();if(!EnumDisplaySettings(target.Name,-1,ref mode))throw new InvalidOperationException(UiLanguage.Text("虚拟副屏已失效。", "The virtual display is no longer available."));
        if(Profiles.Supports(new((int)mode.Width,(int)mode.Height,mode.Frequency),profile))return;
        mode.Width=(uint)profile.Width;mode.Height=(uint)profile.Height;mode.Frequency=(uint)profile.Fps;mode.Fields=0x80000|0x100000|0x400000;
        if(ChangeDisplaySettingsEx(target.Name,ref mode,IntPtr.Zero,2,IntPtr.Zero)!=0)
        {
            if(profile.Fps==60)
            {
                mode.Frequency=59;
                if(ChangeDisplaySettingsEx(target.Name,ref mode,IntPtr.Zero,2,IntPtr.Zero)!=0)
                    throw new InvalidOperationException(UiLanguage.Text("Windows 拒绝所选显示模式。", "Windows rejected the selected display mode."));
            }
            else throw new InvalidOperationException(UiLanguage.Text("Windows 拒绝所选显示模式。", "Windows rejected the selected display mode."));
        }
        if(ChangeDisplaySettingsEx(target.Name,ref mode,IntPtr.Zero,1,IntPtr.Zero)!=0||!Profiles.Supports(Current(target),profile))throw new InvalidOperationException(UiLanguage.Text("Windows 副屏模式读回不一致。", "The Windows virtual display did not report the requested mode."));
    }
    static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase) { "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "Windows.UI.Core.CoreWindow" };
    public static int Recall(Target target)
    {
        var primary=Screen.PrimaryScreen?.WorkingArea??throw new InvalidOperationException(UiLanguage.Text("主屏不可用。", "The primary display is unavailable."));int count=0;
        var classBuffer=new System.Text.StringBuilder(64);
        EnumWindows((hwnd,_)=>{
            if(!IsWindowVisible(hwnd)||IsIconic(hwnd)||!GetWindowRect(hwnd,out var r)||r.Right<=r.Left||r.Bottom<=r.Top)return true;
            if(DwmGetWindowAttribute(hwnd,14,out var cloaked,sizeof(int))==0&&cloaked!=0)return true;
            var exStyle=GetWindowLong(hwnd,-20);
            const int wsExToolWindow=0x80, wsExAppWindow=0x40000;
            if((exStyle&wsExToolWindow)!=0&&(exStyle&wsExAppWindow)==0)return true;
            classBuffer.Clear();
            if(GetClassName(hwnd,classBuffer,classBuffer.Capacity)>0&&ShellWindowClasses.Contains(classBuffer.ToString()))return true;
            var box=Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom);if(!target.Bounds.Contains(new Point(box.Left+box.Width/2,box.Top+box.Height/2)))return true;
            if(IsZoomed(hwnd))
            {
                ShowWindow(hwnd,9); // SW_RESTORE
                if(GetWindowRect(hwnd,out var restored)&&restored.Right>restored.Left&&restored.Bottom>restored.Top)
                    box=Rectangle.FromLTRB(restored.Left,restored.Top,restored.Right,restored.Bottom);
            }
            if(SetWindowPos(hwnd,IntPtr.Zero,primary.Left+Math.Min(24*count,150),primary.Top+Math.Min(24*count,150),Math.Min(box.Width,primary.Width),Math.Min(box.Height,primary.Height),0x0010|0x0004))count++;
            return true;
        },IntPtr.Zero);return count;
    }
}
