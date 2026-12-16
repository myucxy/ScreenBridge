using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class DisplayPreparationRequiredException(string message) : InvalidOperationException(message);

static class DriverSetup
{
    public const string InstallSwitch = "--install-screenbridge-display-driver";
    public const string NetworkSwitch = "--allow-screenbridge-private-network";
    internal const string OutputNetworkSwitch = "--allow-screenbridge-output-network";
    const string HardwareId = @"Root\MttVDD";
    static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    public static async Task RequestInstall(string capture, bool installDriver, CancellationToken cancellation = default)
        => await Request(installDriver?InstallSwitch:NetworkSwitch, cancellation, capture);

    internal static async Task RequestVirtualDisplays(int count, IEnumerable<Mode>? modes=null, bool enable=false, CancellationToken cancellation = default)
        => await Request(enable?VirtualDisplaySetup.EnableSwitch:VirtualDisplaySetup.Switch, cancellation, [count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ..(modes??[]).Select(mode=>FormattableString.Invariant($"{mode.Width}x{mode.Height}@{mode.Rate:0}"))]);

    internal static Task RequestVirtualDisplayGpuPreference(string? friendlyName, CancellationToken cancellation) =>
        Request(VirtualDisplaySetup.GpuSwitch, cancellation, friendlyName is null ? ["default"] : ["name", friendlyName]);

    internal static DisplayPreparationRequiredException PreparationRequired() => new(Text(
        "请先断开全部串流，勾选要使用的屏幕，然后在本机诊断中点击「一键准备 Windows」。",
        "Disconnect all streams, select the displays you want to use, then choose Prepare Windows in PC diagnostics."));

    internal static string? DriverNotice(WindowsDisplay.DriverState state) => state switch
    {
        WindowsDisplay.DriverState.Disabled => Text("虚拟显示适配器已禁用。点击「连接」可授权启用，也可在本机诊断中选择「一键准备 Windows」。", "Virtual display adapter disabled. Select Connect to authorize enabling it, or choose Prepare Windows in PC diagnostics."),
        WindowsDisplay.DriverState.Fault => Text("虚拟显示适配器未正常启动。请在设备管理器中检查设备状态。", "The virtual display adapter did not start. Check its status in Device Manager."),
        WindowsDisplay.DriverState.Ambiguous => Text("检测到多个虚拟显示驱动实例，无法确定要启用的设备。", "Multiple virtual display driver instances were found. The adapter cannot be identified safely."),
        _ => null
    };

    internal static bool NeedsEnable(WindowsDisplay.DriverState state,bool interactive)
    {
        if(state==WindowsDisplay.DriverState.Disabled && interactive)return true;
        if(DriverNotice(state) is {} notice)throw new InvalidOperationException(notice);
        return false;
    }

    internal static async Task RequestOutputNetwork(string[] captures, CancellationToken cancellation = default)
        => await Request(OutputNetworkSwitch, cancellation, captures);

    static async Task Request(string command, CancellationToken cancellation, params string[] values)
    {
        if(!SetupPayload.Bundled)throw new InvalidOperationException(Text("请使用 Windows 一体安装包。", "Use the all-in-one Windows setup package."));
        cancellation.ThrowIfCancellationRequested();
        var changingDisplays=command is InstallSwitch or VirtualDisplaySetup.Switch or VirtualDisplaySetup.EnableSwitch;
        var prior=changingDisplays ? WindowsDisplay.FindPhysicalDisplays(false).FirstOrDefault(p=>p.Primary)?.MonitorId : null;
        var executable=Environment.ProcessPath??throw new InvalidOperationException();
        var start=new ProcessStartInfo(executable){UseShellExecute=true,Verb="runas",WindowStyle=ProcessWindowStyle.Normal};
        start.ArgumentList.Add(command);
        foreach(var value in values)start.ArgumentList.Add(value);
        try
        {
            // Recheck immediately before each UAC request, including a second step after installation.
            // The elevated process independently acquires the writer guard before touching the driver.
            using var reservation = changingDisplays || command == VirtualDisplaySetup.GpuSwitch ? DisplayMaintenance.ReserveSetup() : null;
            using var child=await Task.Run(()=>Process.Start(start),cancellation)??throw new InvalidOperationException();
            // Never release the host's busy gate in the middle of a driver transaction or its rollback.
            await child.WaitForExitAsync(changingDisplays || command == VirtualDisplaySetup.GpuSwitch ? CancellationToken.None : cancellation);
            if (command == VirtualDisplaySetup.GpuSwitch) MultiDisplay.InvalidateTopologyCache();
            if (child.ExitCode == DisplayMaintenance.Busy) throw new InvalidOperationException(DisplayMaintenance.DisconnectMessage);
            if (child.ExitCode == VirtualDisplaySetup.GpuFailed) throw new InvalidOperationException(Text("显卡切换未通过验证，已保留或恢复原配置。请检查实体主屏和显卡驱动。", "GPU verification failed. The original configuration was kept or restored. Check the physical primary and graphics driver."));
            if (child.ExitCode == VirtualDisplaySetup.GpuRestoreFailed) throw new InvalidOperationException(Text("显卡切换失败，无法确认回滚成功。请检查实体主屏、驱动和 .bak 备份。", "GPU switch failed and rollback could not be verified. Check the physical primary, driver and .bak backup."));
            if(child.ExitCode==VirtualDisplaySetup.RestoreFailed)throw new InvalidOperationException(Text("无法恢复虚拟适配器的停用状态。请检查 Windows 设备管理器。", "Could not return the virtual adapter to its disabled state. Check Windows Device Manager."));
            if(child.ExitCode==VirtualDisplaySetup.ActivationFailed)throw new InvalidOperationException(Text("未能安全启用虚拟副屏，已保持适配器停用。请检查实体主屏与显卡驱动。", "Could not safely activate a virtual secondary display. The adapter remains disabled. Check the physical primary and graphics driver."));
            if(child.ExitCode==VirtualDisplaySetup.DeviceChanged)throw new InvalidOperationException(Text("虚拟显示适配器状态已变化。请刷新后重试。", "The virtual adapter state changed. Refresh and retry."));
            // A driver restart can change the primary even if the subsequent firewall step failed.
            if(changingDisplays)
            {
                MultiDisplay.InvalidateTopologyCache();
                if(prior is not null && System.Diagnostics.Process.GetCurrentProcess().SessionId!=0)
                    await WindowsDisplay.EnsurePhysicalPrimary(prior,afterDriverChange:true);
            }
            if(child.ExitCode==3010)throw new InvalidOperationException(Text("驱动已安装。请重启 Windows 后再连接。", "The driver is installed. Restart Windows, then connect again."));
            if(child.ExitCode==1260)throw new InvalidOperationException(Text("Windows 防火墙策略阻止添加局域网规则。请在高级设置检查网络。", "Windows Firewall policy blocked the local network rules. Check the network under Advanced."));
            if(child.ExitCode==5)throw new InvalidOperationException(Text("需要管理员权限才能完成此操作。", "Administrator permission is required for this operation."));
            if(child.ExitCode==1223)throw new InvalidOperationException(Text("已取消 Windows 授权。", "Windows authorization was canceled."));
            if(child.ExitCode==unchecked((int)0xE0000242))throw new InvalidOperationException(Text("请在弹出的 Windows 安全窗口中点击「安装」以信任虚拟显示驱动（发布者：SignPath Foundation），然后重试。", "Select Install in the Windows Security prompt to trust the virtual display driver (Publisher: SignPath Foundation), then try again."));
            if(child.ExitCode==1150)throw new InvalidOperationException(Text("当前系统版本不受支持，需要 Windows 10 22H2 或 Windows 11 x64。", "Unsupported Windows version. Windows 10 22H2 or Windows 11 x64 is required."));
            if(child.ExitCode==1168)throw new InvalidOperationException(Text("未找到匹配的虚拟显示驱动（25.7.23），请先在本机诊断中准备 Windows 驱动。", "The expected virtual display driver (25.7.23) was not found. Run Prepare Windows in PC diagnostics."));
            if(child.ExitCode==1460)throw new InvalidOperationException(Text("重启虚拟显示驱动超时，请稍后重试。", "Timed out restarting the virtual display driver. Try again."));
            if(child.ExitCode==1618)throw new InvalidOperationException(Text("另一项 Windows 驱动配置正在进行中，请稍候重试。", "Another Windows driver setup is already in progress. Try again shortly."));
            if(child.ExitCode!=0)throw new InvalidOperationException(Text($"Windows 配置失败（错误码 {child.ExitCode}）。", $"Windows setup failed (code {child.ExitCode})."));
        }
        catch(Win32Exception error) when(error.NativeErrorCode==1223)
        {
            throw new InvalidOperationException(Text("已取消 Windows 授权。", "Windows authorization was canceled."));
        }
    }

    internal static int InstallElevated(string capture, bool installDriver)
    {
        using var identity=WindowsIdentity.GetCurrent();
        if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))return 5;
        using var installLock=new Mutex(false,VirtualDisplaySetup.SetupMutex);
        try
        {
            if(!installLock.WaitOne(TimeSpan.FromSeconds(8)))return 1618;
        }
        catch(AbandonedMutexException) { }
        try
        {
            capture=Path.GetFullPath(capture);
            if(!CapturePathExpected(capture)||!SetupPayload.Matches(capture,SetupPayload.CaptureHash))return 13;
            using var maintenance = installDriver ? DisplayMaintenance.TryEnterMaintenance() : null;
            if (installDriver && maintenance == null) return DisplayMaintenance.Busy;
            var result=installDriver&&!WindowsDisplay.HasInstalledDriver()?InstallDriver():0;
            if(Environment.ProcessPath is { } hostExe)CaptureService.InstallOrUpdate(hostExe);
            if(result==3010){ConfigureFirewall(capture);return result;}
            if(result!=0)return result;
            return ConfigureFirewall(capture)?result:1260;
        }
        catch(Win32Exception error){return error.NativeErrorCode;}
        catch(IOException){return 13;}
        catch(InvalidOperationException){return 13;}
        catch(UnauthorizedAccessException){return 5;}
        finally{installLock.ReleaseMutex();}
    }

    static int InstallDriver()
    {
        if(RuntimeInformation.OSArchitecture!=Architecture.X64||!OperatingSystem.IsWindowsVersionAtLeast(10,0,19045))return 1150;
        var staging=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),$"WyseDriver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var payload=SetupPayload.Read("Driver");
            if(Convert.ToHexString(SHA256.HashData(payload))!=SetupPayload.DriverHash)return 13;
            payload.Position=0;
            using var archive=new ZipArchive(payload);
            foreach(var file in new[]{"MttVDD.inf","MttVDD.dll","mttvdd.cat"})
            {
                var entry=archive.Entries.Single(candidate=>candidate.Name.Equals(file,StringComparison.OrdinalIgnoreCase));
                entry.ExtractToFile(Path.Combine(staging,file));
            }
            // Seed default vdd_settings.xml on a fresh PC before driver start so MttVDD brings up 1 virtual display immediately.
            var configFile=VirtualDisplaySetup.CheckedSettingsPath(VirtualDisplaySetup.ConfigurationDirectory(), createDirectory:true);
            if (configFile == null) return 13;
            if(!File.Exists(configFile)&&archive.Entries.FirstOrDefault(candidate=>candidate.Name.Equals("vdd_settings.xml",StringComparison.OrdinalIgnoreCase)) is { } settingsEntry)
            {
                using var input = settingsEntry.Open();
                var seed = XDocument.Load(input, LoadOptions.PreserveWhitespace);
                VirtualDisplaySetup.ApplyGpuPreference(seed, HostGpuPolicy.FreshInstallPreference(HostGpuPolicy.Read()));
                var temp = configFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        seed.Save(output, SaveOptions.DisableFormatting);
                    File.Move(temp, configFile, overwrite:false);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            return AddDevice(Path.Combine(staging,"MttVDD.inf"));
        }
        finally { try { if(Directory.Exists(staging))Directory.Delete(staging,recursive:true); } catch(Exception error) when(error is IOException or UnauthorizedAccessException) { } }
    }

    public static bool HasFirewallRules(string capture)
    {
        capture=Path.GetFullPath(capture);
        if(!CapturePathExpected(capture))return false;
        var policyType=Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        if(policyType is null)return false;
        try
        {
            dynamic policy=Activator.CreateInstance(policyType)!;
            foreach(var (protocol,ports) in FirewallPorts(capture))
            {
                dynamic rule=policy.Rules.Item(FirewallRuleName(capture,protocol));
                if(!(bool)rule.Enabled||(int)rule.Profiles!=2||(int)rule.Direction!=1||(int)rule.Action!=1||
                    (int)rule.Protocol!=protocol||!ports.Equals((string)rule.LocalPorts,StringComparison.Ordinal)||
                    !capture.Equals((string)rule.ApplicationName,StringComparison.OrdinalIgnoreCase)||
                    !"LocalSubnet".Equals((string)rule.RemoteAddresses,StringComparison.OrdinalIgnoreCase))return false;
            }
            return true;
        }
        catch(COMException){return false;}
    }

    static bool CapturePathExpected(string path) => !path.StartsWith(@"\\",StringComparison.Ordinal) && CapturePort(path) != 0;

    static int CapturePort(string path)
    {
        if(path.EndsWith(@"\ScreenBridge\capture\sunshine.exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\WyseHost\capture\sunshine.exe", StringComparison.OrdinalIgnoreCase))return ManagedCapture.VideoPort;
        if(!Path.GetFileName(path).Equals("sunshine.exe",StringComparison.OrdinalIgnoreCase))return 0;
        var slot=Path.GetDirectoryName(path);
        if(slot is null || !int.TryParse(Path.GetFileName(slot),out var port) || port<ManagedCapture.VideoPort ||
            port>65514 || (port-ManagedCapture.VideoPort)%DisplayLayoutPlan.PortInterval!=0)return 0;
        var parent=Path.GetDirectoryName(slot);
        return parent?.EndsWith(@"\ScreenBridge\capture-outputs",StringComparison.OrdinalIgnoreCase)==true ||
            parent?.EndsWith(@"\WyseHost\capture-outputs",StringComparison.OrdinalIgnoreCase)==true ? port : 0;
    }

    static (int Protocol,string Ports)[] FirewallPorts(string capture)
    {
        var port=CapturePort(capture);
        return [(6,$"{port-5},{port},{port+21}"),(17,$"{port+9}-{port+11}")];
    }

    static string FirewallRuleName(string capture,int protocol)
    {
        var suffix=Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(capture.ToUpperInvariant())))[..12];
        return $"ScreenBridge LAN Display {suffix} {protocol}";
    }

    internal static bool ConfigureServiceFirewall(string runtimeSunshine)
    {
        var policyType=Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        var ruleType=Type.GetTypeFromProgID("HNetCfg.FWRule");
        if(policyType is null||ruleType is null)return false;
        try
        {
            dynamic policy=Activator.CreateInstance(policyType)!;
            foreach(var (protocol,ports) in new[]{(6,"48984-49500"),(17,"48990-49500")})
            {
                var ruleName=$"ScreenBridge Capture Service {protocol}";
                try { policy.Rules.Remove(ruleName); }
                catch(COMException error) when(error.HResult==unchecked((int)0x80070002)) { }
                dynamic rule=Activator.CreateInstance(ruleType)!;
                rule.Name=ruleName;
                rule.ApplicationName=runtimeSunshine;
                rule.Protocol=protocol;
                rule.LocalPorts=ports;
                rule.RemoteAddresses="LocalSubnet";
                rule.Profiles=2;
                rule.Direction=1;
                rule.Action=1;
                rule.EdgeTraversal=false;
                rule.Enabled=true;
                policy.Rules.Add(rule);
            }
            return true;
        }
        catch(COMException){return false;}
    }

    static bool ConfigureFirewall(string capture)
    {
        var policyType=Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        var ruleType=Type.GetTypeFromProgID("HNetCfg.FWRule");
        if(policyType is null||ruleType is null)return false;
        try
        {
            dynamic policy=Activator.CreateInstance(policyType)!;
            foreach(var (protocol,ports) in FirewallPorts(capture))
            {
                var ruleName=FirewallRuleName(capture,protocol);
                try { policy.Rules.Remove(ruleName); }
                catch(COMException error) when(error.HResult==unchecked((int)0x80070002)) { }
                dynamic rule=Activator.CreateInstance(ruleType)!;
                rule.Name=ruleName;
                rule.ApplicationName=capture;
                rule.Protocol=protocol;
                rule.LocalPorts=ports;
                rule.RemoteAddresses="LocalSubnet";
                rule.Profiles=2;
                rule.Direction=1;
                rule.Action=1;
                rule.EdgeTraversal=false;
                rule.Enabled=true;
                policy.Rules.Add(rule);
            }
            return true;
        }
        catch(COMException){return false;}
    }

    static int AddDevice(string inf)
    {
        var driverClass=DisplayClass;
        var devices=SetupDiCreateDeviceInfoList(ref driverClass,IntPtr.Zero);
        if(devices==new IntPtr(-1))throw new Win32Exception();
        var info=new DeviceInfo { Size=Marshal.SizeOf<DeviceInfo>() };
        var registered=false;
        var installed=false;
        try
        {
            const uint generateId=1, hardwareIdProperty=1, register=0x19;
            if(!SetupDiCreateDeviceInfo(devices,"Display",ref driverClass,null,IntPtr.Zero,generateId,ref info))throw new Win32Exception();
            var hardware=Encoding.Unicode.GetBytes(HardwareId+"\0\0");
            if(!SetupDiSetDeviceRegistryProperty(devices,ref info,hardwareIdProperty,hardware,hardware.Length)||
                !SetupDiCallClassInstaller(register,devices,ref info))throw new Win32Exception();
            registered=true;
            const uint nonInteractive=4;
            const int publisherNotTrusted=unchecked((int)0xE0000242);
            if(!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero,HardwareId,inf,nonInteractive,out var reboot))
            {
                var error=Marshal.GetLastWin32Error();
                if(error!=publisherNotTrusted)throw new Win32Exception(error);
                // On a fresh PC where SignPath Foundation is not yet in Trusted Publishers,
                // allow Windows itself to show the native driver publisher trust dialog.
                if(!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero,HardwareId,inf,0,out reboot))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            installed=true;
            return reboot?3010:0;
        }
        finally
        {
            if(registered&&!installed)SetupDiCallClassInstaller(5,devices,ref info);
            SetupDiDestroyDeviceInfoList(devices);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo { public int Size; public Guid Class; public uint Device; public UIntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError=true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid driverClass,IntPtr window);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiCreateDeviceInfo(IntPtr list,string name,ref Guid driverClass,string? description,IntPtr window,uint flags,ref DeviceInfo result);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiSetDeviceRegistryProperty(IntPtr list,ref DeviceInfo info,uint property,byte[] value,int length);
    [DllImport("setupapi.dll", SetLastError=true)] static extern bool SetupDiCallClassInstaller(uint operation,IntPtr list,ref DeviceInfo info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);
    [DllImport("newdev.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr window,string hardwareId,string inf,uint flags,out bool reboot);
}
