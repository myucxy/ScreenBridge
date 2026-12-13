using System.Runtime.InteropServices;
using System.Diagnostics;
using Microsoft.Win32;

namespace ScreenBridge;

static partial class WindowsDisplay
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
    [DllImport("cfgmgr32.dll",ExactSpelling=true)]static extern uint CM_Get_DevNode_Status(out uint status,out uint problem,uint device,uint flags);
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
    internal sealed record PhysicalTarget(string Name,string Id,string Caption,Rectangle Bounds,string? MonitorId,bool Primary);
    internal sealed record DisplayPlacement(string DeviceName,int X,int Y,Profile? Profile=null);
    static DevMode EmptyMode()=>new(){Size=(ushort)Marshal.SizeOf<DevMode>()};
    static IEnumerable<Device> AllDisplayDevices()
    {
        for(uint index=0;;index++)
        {
            var device=new Device{Size=Marshal.SizeOf<Device>()};if(!EnumDisplayDevices(null,index,ref device,0))break;
            yield return device;
        }
    }
    static IEnumerable<Device> VirtualDevices() => AllDisplayDevices().Where(device=>IsWyseDriver(device.Id,device.Caption));

    static bool IsWyseDriver(string id, string caption) => id.Equals(@"Root\MttVDD",StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"Root\MttVDD\",StringComparison.OrdinalIgnoreCase) || caption.Equals("Virtual Display Driver",StringComparison.OrdinalIgnoreCase);

    public static bool DriverPresent()=>HasInstalledDriver();

    public static bool HasInstalledDriver()
        => InstalledDriverDevices().Any();

    internal enum DriverState { Missing, Ready, Disabled, Fault, Ambiguous }

    internal static DriverState ClassifyDriver(int instances, uint? status, uint problem)
    {
        const uint started=0x8, hasProblem=0x400, disabled=22;
        if(instances==0)return DriverState.Missing;
        if(instances!=1)return DriverState.Ambiguous;
        if(status is not {} flags)return DriverState.Fault;
        if((flags & hasProblem)!=0)return problem==disabled ? DriverState.Disabled : DriverState.Fault;
        return (flags & started)!=0 ? DriverState.Ready : DriverState.Fault;
    }

    internal static DriverState DriverStatus()
    {
        var devices=InstalledDriverDevices().Take(2).ToArray();
        if(devices.Length!=1)return ClassifyDriver(devices.Length,null,0);
        return DriverStatus(devices[0]);
    }

    internal static DriverState DriverStatus(string instance) =>
        CM_Locate_DevNodeW(out var node,instance,0)==0 && CM_Get_DevNode_Status(out var flags,out var problem,node,0)==0
            ? ClassifyDriver(1,flags,problem) : DriverState.Fault;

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

    public static Target? Find(bool useCache = true)
    {
        var candidates=FindVirtualDisplays(useCache);
        return candidates.Count==1?candidates[0]:null;
    }

    static readonly object _displayCacheGate = new();
    static long _displayCacheGeneration = 1;
    static (long Epoch, long Gen, long Tick, IReadOnlyList<Target> Value)? _virtualDisplayCache;
    static (long Epoch, long Gen, long Tick, IReadOnlyList<PhysicalTarget> Value)? _physicalDisplayCache;
    const long DisplayCacheTtlMs = 1_500;

    internal static void InvalidateDisplayCache()
    {
        Interlocked.Increment(ref _displayCacheGeneration);
        lock (_displayCacheGate)
        {
            _virtualDisplayCache = null;
            _physicalDisplayCache = null;
        }
    }

    public static IReadOnlyList<Target> FindVirtualDisplays(bool useCache = true)
    {
        var epoch = MultiDisplay.TopologyEpoch;
        var gen = Volatile.Read(ref _displayCacheGeneration);
        if (useCache)
        {
            var now = Environment.TickCount64;
            lock (_displayCacheGate)
            {
                if (_virtualDisplayCache is { } cached && cached.Epoch == epoch && cached.Gen == gen && now - cached.Tick < DisplayCacheTtlMs)
                    return cached.Value;
            }
        }
        var candidates=new List<Target>();
        foreach(var device in VirtualDevices())
        {
            if((device.Flags&1)==0||(device.Flags&4)!=0||(device.Flags&8)!=0)continue;
            var mode=EmptyMode();
            if(!EnumDisplaySettings(device.Name,-1,ref mode)||mode.Width==0||mode.Height==0)continue;
            candidates.Add(new(device.Name,device.Id,device.Caption,new Rectangle(mode.X,mode.Y,(int)mode.Width,(int)mode.Height),MonitorId(device.Name)));
        }
        var result = candidates.ToArray();
        lock (_displayCacheGate)
        {
            if (MultiDisplay.TopologyEpoch == epoch && Volatile.Read(ref _displayCacheGeneration) == gen)
                _virtualDisplayCache = (epoch, gen, Environment.TickCount64, result);
        }
        return result;
    }

    internal static IReadOnlyList<PhysicalTarget> FindPhysicalDisplays(bool useCache = true)
    {
        var epoch = MultiDisplay.TopologyEpoch;
        var gen = Volatile.Read(ref _displayCacheGeneration);
        if (useCache)
        {
            var now = Environment.TickCount64;
            lock (_displayCacheGate)
            {
                if (_physicalDisplayCache is { } cached && cached.Epoch == epoch && cached.Gen == gen && now - cached.Tick < DisplayCacheTtlMs)
                    return cached.Value;
            }
        }
        var list=new List<PhysicalTarget>();
        foreach(var device in AllDisplayDevices())
        {
            if(IsWyseDriver(device.Id,device.Caption))continue;
            if((device.Flags&1)==0||(device.Flags&8)!=0)continue;
            var mode=EmptyMode();
            if(!EnumDisplaySettings(device.Name,-1,ref mode)||mode.Width==0||mode.Height==0)continue;
            list.Add(new(device.Name,device.Id,device.Caption,new Rectangle(mode.X,mode.Y,(int)mode.Width,(int)mode.Height),MonitorId(device.Name),(device.Flags&4)!=0));
        }
        var result = list.ToArray();
        lock (_displayCacheGate)
        {
            if (MultiDisplay.TopologyEpoch == epoch && Volatile.Read(ref _displayCacheGeneration) == gen)
                _physicalDisplayCache = (epoch, gen, Environment.TickCount64, result);
        }
        return result;
    }

    public static string? PrimaryMonitorId()
    {
        var primary=FindPhysicalDisplays().FirstOrDefault(display=>display.Primary);
        if(primary is not null)return primary.MonitorId;
        return Screen.PrimaryScreen is { } screen?MonitorId(screen.DeviceName):null;
    }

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
        var live = UniqueSecondary(target, FindVirtualDisplays(useCache:false));
        if (live is null) return false;
        var mode=EmptyMode();
        mode.Fields=0x20|0x80000|0x100000;
        const uint updateRegistryAndStage=0x10000001;
        var changed = ChangeDisplaySettingsEx(live.Name,ref mode,IntPtr.Zero,updateRegistryAndStage,IntPtr.Zero)==0&&
            ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero)==0;
        MultiDisplay.InvalidateTopologyCache();
        return changed &&
            FindVirtualDisplays(useCache: false).All(screen=>!string.IsNullOrWhiteSpace(live.MonitorId)
                ? !StringComparer.OrdinalIgnoreCase.Equals(screen.MonitorId,live.MonitorId)
                : !StringComparer.OrdinalIgnoreCase.Equals(screen.Name,live.Name));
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

    internal static bool TryEnableVirtualDisplays(int count,IReadOnlyList<string>? preferredMonitorPaths=null)
    {
        if (FindVirtualDisplays().Count >= count) return true;
        var physicals = FindPhysicalDisplays();
        var primary = physicals.FirstOrDefault(display => display.Primary);
        if (!DriverPresent() || primary is null) return false;
        if (TryActivateConfiguredPaths(count, preferredMonitorPaths)) return true;
        var preferredSet = preferredMonitorPaths is { Count: > 0 }
            ? new HashSet<string>(preferredMonitorPaths, StringComparer.OrdinalIgnoreCase) : null;
        var devices = VirtualDevices().Where(device => (device.Flags & 5) == 0)
            .OrderByDescending(device => preferredSet is not null && MonitorId(device.Name) is { } mid && preferredSet.Contains(mid))
            .ToArray();
        var activeBounds = physicals.Select(p => p.Bounds).Concat(FindVirtualDisplays().Select(v => v.Bounds)).ToArray();
        var rightmost = activeBounds.OrderByDescending(b => b.Right).First();
        var x = rightmost.Right;
        var y = primary.Bounds.Top;
        if (y + 480 <= rightmost.Top || y >= rightmost.Bottom) y = rightmost.Top;
        var staged = new List<Device>();
        const uint tested = 2, updateRegistryAndStage = 0x10000001;
        foreach (var device in devices)
        {
            var mode = EmptyMode();
            if ((!EnumDisplaySettings(device.Name, -2, ref mode) || mode.Width == 0 || mode.Height == 0) &&
                !EnumDisplaySettings(device.Name, 0, ref mode)) continue;
            var clean = EmptyMode();
            clean.X = x;
            clean.Y = y;
            clean.Width = mode.Width;
            clean.Height = mode.Height;
            clean.Frequency = mode.Frequency > 0 ? mode.Frequency : 60;
            clean.Fields = 0x20 | 0x80000 | 0x100000 | 0x400000;
            if (ChangeDisplaySettingsEx(device.Name, ref clean, IntPtr.Zero, tested, IntPtr.Zero) != 0) continue;
            if (ChangeDisplaySettingsEx(device.Name, ref clean, IntPtr.Zero, updateRegistryAndStage, IntPtr.Zero) != 0) continue;
            staged.Add(device);
            x += (int)clean.Width;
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
        InvalidateDisplayCache();
        if (FindVirtualDisplays().Count >= count) return true;
        TryExtendKnownTopology(allowDisplaySwitch:false);
        InvalidateDisplayCache();
        return FindVirtualDisplays().Count >= count;
    }

    internal static IDisposable TemporarilyActivateConfiguredDisplays(int count)
    {
        const uint activePaths=2, supplied=0x20, apply=0x80;
        for (var attempt=0; attempt<3; attempt++)
        {
            if(GetDisplayConfigBufferSizes(activePaths,out var pathCount,out var modeCount)!=0||pathCount==0)break;
            var paths=new DisplayPath[pathCount];
            var modes=Marshal.AllocHGlobal(checked((int)Math.Max(1,modeCount)*64));
            var restore=new RestoreDisplayConfiguration(modes);
            var handedOff=false;
            try
            {
                var status=QueryDisplayConfig(activePaths,ref pathCount,paths,ref modeCount,modes,0);
                if(status==122)continue;
                if(status!=0)break;
                if(FindVirtualDisplays(useCache:false).Count<count)
                {
                    restore.Restore=()=>{
                        if(SetDisplayConfig(pathCount,paths,modeCount,modes,supplied|apply)!=0)
                            throw new InvalidOperationException("Could not restore the display configuration.");
                        InvalidateDisplayCache();
                    };
                    if(!TryActivateConfiguredPaths(count,null))break;
                }
                handedOff=true;
                return restore;
            }
            finally { if(!handedOff)restore.Dispose(); }
        }
        throw new InvalidOperationException("Could not temporarily activate two existing virtual displays.");
    }

    sealed class RestoreDisplayConfiguration(nint modes) : IDisposable
    {
        internal Action? Restore { get; set; }
        public void Dispose()
        {
            var current=Interlocked.Exchange(ref modes,IntPtr.Zero);
            if(current==IntPtr.Zero)return;
            try { Restore?.Invoke(); }
            finally { Marshal.FreeHGlobal(current); }
        }
    }

    static bool TryActivateConfiguredPaths(int count,IReadOnlyList<string>? preferredMonitorPaths)
    {
        const uint allPaths=1, invalidMode=uint.MaxValue;
        const int insufficientBuffer=122;
        DisplayPath[] entries=[];
        IntPtr modesPtr=IntPtr.Zero;
        uint capturedModeCount=0;
        try
        {
            for(var attempt=0;attempt<3;attempt++)
            {
                if(modesPtr!=IntPtr.Zero){Marshal.FreeHGlobal(modesPtr);modesPtr=IntPtr.Zero;}
                if(GetDisplayConfigBufferSizes(allPaths,out var pathCount,out var modeCount)!=0 || pathCount==0)return false;
                var paths=new DisplayPath[pathCount];
                modesPtr=Marshal.AllocHGlobal(checked((int)Math.Max(1,modeCount)*64));
                var status=QueryDisplayConfig(allPaths,ref pathCount,paths,ref modeCount,modesPtr,0);
                if(status==insufficientBuffer)continue;
                if(status!=0)return false;
                entries=paths.Take((int)pathCount).ToArray();
                capturedModeCount=modeCount;
                break;
            }
            if(entries.Length==0)return false;
            var active=entries.Where(path=>(path.Flags&1)!=0).ToList();
            if(active.Count==0)return false;
            var needed=count-FindVirtualDisplays().Count;
            if(needed<=0)return true;

            var preferredOrder=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            if(preferredMonitorPaths is not null)
                for(var i=0;i<preferredMonitorPaths.Count;i++)preferredOrder.TryAdd(preferredMonitorPaths[i],i);

            var inactiveVirtuals=new List<(DisplayPath Path,int Priority)>();
            foreach(var path in entries.Where(path=>(path.Flags&1)==0&&path.Target.Available!=0))
            {
                var monitor=new TargetName{Type=2,Size=(uint)Marshal.SizeOf<TargetName>(),Adapter=path.Target.Adapter,Id=path.Target.Id};
                if(DisplayConfigGetDeviceInfo(ref monitor)!=0||!monitor.MonitorPath.StartsWith(@"\\?\DISPLAY#MTT1337#",StringComparison.OrdinalIgnoreCase))continue;
                var priority=preferredOrder.TryGetValue(monitor.MonitorPath,out var idx)?idx:int.MaxValue;
                inactiveVirtuals.Add((path,priority));
            }

            var assigned=0;
            foreach(var (path,_) in inactiveVirtuals.OrderBy(item=>item.Priority))
            {
                if(active.Any(existing=>existing.Target.Adapter==path.Target.Adapter&&existing.Target.Id==path.Target.Id ||
                    existing.SourceAdapterLow==path.SourceAdapterLow&&existing.SourceAdapterHigh==path.SourceAdapterHigh&&existing.SourceId==path.SourceId))continue;
                var enabled=path;
                enabled.Flags=1;
                enabled.SourceMode=invalidMode;
                enabled.Target.Mode=invalidMode;
                active.Add(enabled);
                if(++assigned>=needed)break;
            }
            if(assigned!=needed)return false;

            // Preserve existing SourceMode/Target.Mode on already-active paths and omit SDC_SAVE_TO_DATABASE
            // so activating a new virtual display never wipes the user's saved monitor layout.
            var requested=active.ToArray();
            const uint supplied=0x20, validate=0x40, apply=0x80, allowChanges=0x400;
            if(SetDisplayConfig((uint)requested.Length,requested,capturedModeCount,modesPtr,supplied|validate|allowChanges)==0 &&
                SetDisplayConfig((uint)requested.Length,requested,capturedModeCount,modesPtr,supplied|apply|allowChanges)==0)
            {
                InvalidateDisplayCache();
                if(FindVirtualDisplays().Count>=count) return true;
            }

            // Fallback without existing mode array (still omitting SDC_SAVE_TO_DATABASE).
            var fallback=active.Select(path=>{path.SourceMode=invalidMode;path.Target.Mode=invalidMode;return path;}).ToArray();
            if(SetDisplayConfig((uint)fallback.Length,fallback,0,IntPtr.Zero,supplied|validate|allowChanges)!=0)return false;
            var fallbackApplied = SetDisplayConfig((uint)fallback.Length,fallback,0,IntPtr.Zero,supplied|apply|allowChanges)==0;
            InvalidateDisplayCache();
            return fallbackApplied && FindVirtualDisplays().Count>=count;
        }
        finally { if(modesPtr!=IntPtr.Zero)Marshal.FreeHGlobal(modesPtr); }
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
        InvalidateDisplayCache();
        if (!allowDisplaySwitch) return extended && Find(useCache: false) is not null;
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
        var applied = ChangeDisplaySettingsEx(target.Name,ref mode,IntPtr.Zero,1,IntPtr.Zero)==0;
        InvalidateDisplayCache();
        if(!applied||!Profiles.Supports(Current(target),profile))throw new InvalidOperationException(UiLanguage.Text("Windows 副屏模式读回不一致。", "The Windows virtual display did not report the requested mode."));
    }

    internal static bool ApplyModesAndPositions(IReadOnlyList<DisplayPlacement> placements,out string? error,
        IReadOnlySet<string>? batchPaths=null,PhysicalTarget? primary=null)
    {
        error=null;
        if(placements.Count==0)return true;
        const uint cdsTest=2, cdsUpdateRegistryNoReset=0x10000001;
        const uint dmPosition=0x20, dmPelsWidth=0x80000, dmPelsHeight=0x100000, dmDisplayFrequency=0x400000;

        var snapshots=new List<(string Name,DevMode Mode)>(placements.Count);
        var pending=new List<(string Name,DevMode Mode)>(placements.Count);
        var anyChange=false;

        foreach(var item in placements)
        {
            var live=EmptyMode();
            if(!EnumDisplaySettings(item.DeviceName,-1,ref live)||live.Width==0||live.Height==0)
            {
                error=UiLanguage.Text($"虚拟副屏 {item.DeviceName} 不可用。",$"{item.DeviceName} is no longer available.");
                return false;
            }
            var snap=EmptyMode();
            snap.X=live.X;snap.Y=live.Y;snap.Width=live.Width;snap.Height=live.Height;snap.Frequency=live.Frequency;
            snap.Fields=dmPosition|dmPelsWidth|dmPelsHeight|dmDisplayFrequency;
            snapshots.Add((item.DeviceName,snap));

            var target=EmptyMode();
            target.X=item.X;
            target.Y=item.Y;
            var needsPos=live.X!=item.X||live.Y!=item.Y;
            var needsMode=item.Profile is { } prof&&!Profiles.Supports(new((int)live.Width,(int)live.Height,live.Frequency),prof);
            if(needsMode&&item.Profile is { } profile)
            {
                target.Width=(uint)profile.Width;
                target.Height=(uint)profile.Height;
                target.Frequency=(uint)profile.Fps;
                target.Fields=dmPosition|dmPelsWidth|dmPelsHeight|dmDisplayFrequency;
                if(ChangeDisplaySettingsEx(item.DeviceName,ref target,IntPtr.Zero,cdsTest,IntPtr.Zero)!=0)
                {
                    if(profile.Fps==60)
                    {
                        target.Frequency=59;
                        if(ChangeDisplaySettingsEx(item.DeviceName,ref target,IntPtr.Zero,cdsTest,IntPtr.Zero)!=0)
                        {
                            error=UiLanguage.Text("Windows 拒绝所选显示模式或布局。", "Windows rejected the requested display mode or layout.");
                            return false;
                        }
                    }
                    else
                    {
                        error=UiLanguage.Text("Windows 拒绝所选显示模式或布局。", "Windows rejected the requested display mode or layout.");
                        return false;
                    }
                }
            }
            else
            {
                target.Width=live.Width;
                target.Height=live.Height;
                target.Frequency=live.Frequency;
                var isBatchPath=batchPaths is {Count:>0} && MonitorId(item.DeviceName) is {} path && batchPaths.Contains(path);
                // A position-only commit reloads disabled registry modes on newly
                // activated paths. Stage their live sizes with the position as well.
                target.Fields=isBatchPath ? dmPosition|dmPelsWidth|dmPelsHeight|dmDisplayFrequency : dmPosition;
                if((needsPos||isBatchPath)&&ChangeDisplaySettingsEx(item.DeviceName,ref target,IntPtr.Zero,cdsTest,IntPtr.Zero)!=0)
                {
                    error=UiLanguage.Text("Windows 拒绝所选显示器坐标。", "Windows rejected the requested display position.");
                    return false;
                }
            }
            if(needsPos||needsMode)anyChange=true;
            pending.Add((item.DeviceName,target));
        }

        if(!anyChange)return true;

        (string Name, DevMode Mode)? priorPrimary = null;
        if(primary is not null && !StagePhysicalOrigin(primary, out priorPrimary))
        {
            error=PrimaryUnavailable().Message;
            return false;
        }

        for(var i=0;i<pending.Count;i++)
        {
            var (name,mode)=pending[i];
            if(ChangeDisplaySettingsEx(name,ref mode,IntPtr.Zero,cdsUpdateRegistryNoReset,IntPtr.Zero)!=0)
            {
                var rolledBack=RollbackSnapshots(snapshots,i,priorPrimary);
                InvalidateDisplayCache();
                error=rolledBack
                    ? UiLanguage.Text("无法暂存显示器布局配置，已还原原配置。", "Could not stage display layout changes. Previous configuration was restored.")
                    : UiLanguage.Text("无法暂存显示器布局配置，且还原检查未完全确认，请核对 Windows 显示设置。", "Could not stage display layout changes and rollback verification was incomplete. Check Windows display settings.");
                return false;
            }
        }
        if(ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero)!=0)
        {
            var rolledBack=RollbackSnapshots(snapshots,snapshots.Count,priorPrimary);
            InvalidateDisplayCache();
            error=rolledBack
                ? UiLanguage.Text("Windows 无法应用所选显示器布局，已自动还原。", "Windows could not apply the display layout. Previous positions were restored.")
                : UiLanguage.Text("Windows 无法应用所选显示器布局，且回滚核对未完全确认，请检查 Windows 显示设置。", "Windows could not apply the display layout and rollback verification was incomplete. Check Windows display settings.");
            return false;
        }
        InvalidateDisplayCache();
        return true;
    }

    static bool RollbackSnapshots(List<(string Name,DevMode Mode)> snapshots,int count,(string Name,DevMode Mode)? priorPrimary=null)
    {
        const uint cdsUpdateRegistryNoReset=0x10000001;
        var ok=true;
        if(priorPrimary is {} prim)
        {
            var mode=prim.Mode;
            if(ChangeDisplaySettingsEx(prim.Name,ref mode,IntPtr.Zero,cdsUpdateRegistryNoReset,IntPtr.Zero)!=0)ok=false;
        }
        for(var i=0;i<count&&i<snapshots.Count;i++)
        {
            var (name,mode)=snapshots[i];
            if(ChangeDisplaySettingsEx(name,ref mode,IntPtr.Zero,cdsUpdateRegistryNoReset,IntPtr.Zero)!=0)ok=false;
        }
        if(ChangeDisplaySettingsEx(null,IntPtr.Zero,IntPtr.Zero,0,IntPtr.Zero)!=0)ok=false;
        if(priorPrimary is {} expectedPrim)
        {
            var livePrim=EmptyMode();
            var regPrim=EmptyMode();
            if(!EnumDisplaySettings(expectedPrim.Name,-1,ref livePrim)||livePrim.X!=0||livePrim.Y!=0||
                livePrim.Width!=expectedPrim.Mode.Width||livePrim.Height!=expectedPrim.Mode.Height||
                (expectedPrim.Mode.Frequency>0&&livePrim.Frequency!=expectedPrim.Mode.Frequency)||
                !EnumDisplaySettings(expectedPrim.Name,-2,ref regPrim)||regPrim.X!=expectedPrim.Mode.X||regPrim.Y!=expectedPrim.Mode.Y)
                ok=false;
        }
        for(var i=0;i<count&&i<snapshots.Count;i++)
        {
            var (name,expected)=snapshots[i];
            var actual=EmptyMode();
            if(!EnumDisplaySettings(name,-1,ref actual)||actual.X!=expected.X||actual.Y!=expected.Y||actual.Width!=expected.Width||actual.Height!=expected.Height||
                (expected.Frequency>0&&actual.Frequency!=expected.Frequency))
                ok=false;
        }
        return ok;
    }

    internal static void MoveOverlayToPhysicalBounds(IntPtr hwnd,Rectangle bounds)
    {
        const uint swpNoActivate=0x0010, swpShowWindow=0x0040;
        SetWindowPos(hwnd,new IntPtr(-1),bounds.X,bounds.Y,bounds.Width,bounds.Height,swpNoActivate|swpShowWindow);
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
