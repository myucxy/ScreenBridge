using System.Diagnostics;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace ScreenBridge;

static class VirtualDisplaySetup
{
    internal const string Switch = "--configure-screenbridge-virtual-display-count";
    internal const string GpuSwitch = "--configure-screenbridge-virtual-display-gpu";
    internal const int GpuFailed = 7105, GpuRestoreFailed = 7106;
    internal const string SetupMutex = @"Global\ScreenBridgeVirtualDisplaySetup";
    internal const string EnableSwitch = "--enable-screenbridge-virtual-display";
    internal const int ActivationFailed = 7101, RestoreFailed = 7102, DeviceChanged = 7103;

    internal static bool TryParseMode(string value,out Mode mode)
    {
        mode=new(0,0,0);
        var parts=value.Split(['x','@']);
        if(parts.Length!=3||!int.TryParse(parts[0],out var width)||!int.TryParse(parts[1],out var height)||!int.TryParse(parts[2],out var hz))
            return false;
        var longSide=Math.Max(width,height);
        var shortSide=Math.Min(width,height);
        if(width<640||height<480||longSide>3840||shortSide>2160||hz is <24 or >75||(width&1)!=0||(height&1)!=0)return false;
        mode=new(width,height,hz);
        return true;
    }

    internal static string ConfigurationDirectory()
    {
        using var registry = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver");
        return registry?.GetValue("VDDPATH") as string ?? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "VirtualDisplayDriver");
    }

    internal static int ConfiguredCapacity()
    {
        try
        {
            var file=CheckedSettingsPath(ConfigurationDirectory());
            return file != null && File.Exists(file)?(int?)LoadSettings(file).Root?.Element("monitors")?.Element("count")??0:0;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or XmlException or FormatException or OverflowException or ArgumentException or NotSupportedException) { return 0; }
    }

    internal static bool NeedsPreparation(int count, Mode[]? modes)
    {
        var file = CheckedSettingsPath(ConfigurationDirectory());
        if (file == null || !File.Exists(file)) return true;
        var document = LoadSettings(file);
        var previous = new XDocument(document);
        Apply(document, count, modes);
        return !XNode.DeepEquals(previous, document);
    }

    internal static string? CheckedSettingsPath(string directory, bool createDirectory = false)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        directory = Path.GetFullPath(directory);
        if (directory.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(directory).DriveType != DriveType.Fixed) return null;
        for (var folder = new DirectoryInfo(directory); folder != null; folder = folder.Parent)
            if ((folder.Exists || folder.LinkTarget != null) && (folder.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        if (createDirectory) Directory.CreateDirectory(directory);
        for (var folder = new DirectoryInfo(directory); folder != null; folder = folder.Parent)
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var path = Path.Combine(directory, "vdd_settings.xml");
        var file = new FileInfo(path);
        return file.LinkTarget != null || file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0 ? null : path;
    }

    internal static XDocument LoadSettings(string settings, bool diagnostic = false)
    {
        using var input = new FileStream(settings, FileMode.Open, FileAccess.Read,
            (diagnostic ? FileShare.ReadWrite : FileShare.Read) | FileShare.Delete);
        using var reader = XmlReader.Create(input, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    internal static int Configure(int count, IReadOnlyList<Mode>? modes=null, bool enable=false)
    {
        if (count is < 1 or >= DisplayLayoutPlan.MaximumOutputs) return 87;
        return Maintain(enable, gpuOnly:false, (settings, instance, primary) =>
        {
            var document = File.Exists(settings) ? LoadSettings(settings) : new XDocument(new XElement("vdd_settings",
                new XElement("monitors", new XElement("count", 1)), new XElement("resolutions",
                new XElement("resolution", new XElement("width", 1920), new XElement("height", 1080), new XElement("refresh_rate", 60)))));
            var previous = new XDocument(document);
            Apply(document, count, modes);
            if (!enable && File.Exists(settings) && XNode.DeepEquals(previous, document)) return 0;
            return ReplaceAndApply(settings, document,
                () => enable ? EnableForDesktop(instance, primary, count) : RestartAndVerify(instance, primary, 0, null),
                () => enable ? WindowsDisplay.DriverStatus(instance) == WindowsDisplay.DriverState.Disabled
                    : RestartAndVerify(instance, primary, 0, null) == 0, gpuOnly:false);
        });
    }

    internal static int ConfigureGpuPreference(string? friendlyName)
    {
        if (friendlyName != null && !HostGpuPolicy.ValidName(friendlyName)) return 87;
        return Maintain(false, gpuOnly:true, (settings, instance, primary) =>
        {
            if (friendlyName != null && !HostGpuPolicy.Read().Any(a => a.Selectable && a.Name == friendlyName)) return DeviceChanged;
            if (CheckedSettingsPath(ConfigurationDirectory()) != settings) return 13;
            var document = LoadSettings(settings);
            ApplyGpuPreference(document, friendlyName);
            var active = WindowsDisplay.FindVirtualDisplays(false).Count;
            if (!WindowsDisplay.ValidateCurrentPaths()) return GpuFailed;
            WindowsDisplay.VerifyPhysicalAnchor(primary).GetAwaiter().GetResult();
            return ReplaceAndApply(settings, document,
                () => RestartAndVerify(instance, primary, active, friendlyName),
                () => RestartAndVerify(instance, primary, active, null) == 0, gpuOnly:true);
        });
    }

    static int Maintain(bool enable, bool gpuOnly, Func<string,string,string,int> update)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
            !Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0) return 5;
        using var handle = new Mutex(false, SetupMutex);
        try { if (!handle.WaitOne(TimeSpan.FromSeconds(8))) return 1618; }
        catch (AbandonedMutexException) { }
        try
        {
            using var maintenance = DisplayMaintenance.TryEnterMaintenance();
            if (maintenance == null) return DisplayMaintenance.Busy;
            var instances = WindowsDisplay.InstalledDriverDevices().ToArray();
            if (instances.Length != 1 || !IsBundledVersion(instances[0])) return 1168;
            if (WindowsDisplay.DriverStatus(instances[0]) != (enable ? WindowsDisplay.DriverState.Disabled : WindowsDisplay.DriverState.Ready)) return DeviceChanged;
            var primary = WindowsDisplay.FindPhysicalDisplays(false).SingleOrDefault(p => p.Primary && p.Bounds.Location == Point.Empty)?.MonitorId;
            if (string.IsNullOrWhiteSpace(primary) || !WindowsDisplay.ValidateCurrentPaths()) return gpuOnly ? GpuFailed : ActivationFailed;
            WindowsDisplay.VerifyPhysicalAnchor(primary).GetAwaiter().GetResult();
            var settings = CheckedSettingsPath(ConfigurationDirectory(), createDirectory:!gpuOnly);
            if (settings == null || gpuOnly && !File.Exists(settings)) return 13;
            return update(settings, instances[0], primary);
        }
        catch (InvalidOperationException) { return gpuOnly ? GpuFailed : ActivationFailed; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException or InvalidDataException or
            System.ComponentModel.Win32Exception or ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            return 13;
        }
        finally { handle.ReleaseMutex(); }
    }

    static int RestartAndVerify(string instance, string primary, int active, string? expectedGpu)
    {
        int result;
        try { result = ChangeDevice(instance, "/restart-device"); }
        finally
        {
            // Even a timeout or nonzero PnP exit can leave a changed display topology.
            MultiDisplay.InvalidateTopologyCache();
            WindowsDisplay.EnsurePhysicalPrimary(primary, afterDriverChange:true).GetAwaiter().GetResult();
        }
        if (result != 0) return result;
        var wait = Stopwatch.StartNew();
        do
        {
            try
            {
                WindowsDisplay.VerifyPhysicalAnchor(primary).GetAwaiter().GetResult();
                var displays = WindowsDisplay.FindVirtualDisplays(false);
                if (WindowsDisplay.DriverStatus(instance) == WindowsDisplay.DriverState.Ready && displays.Count >= active && WindowsDisplay.ValidateCurrentPaths())
                {
                    if (expectedGpu == null || displays.Count == 0) return 0;
                    var hardware = DxgiInventory.Read();
                    if (displays.All(d => WindowsDisplay.OutputOwner(hardware, d.Name) == expectedGpu)) return 0;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException) { }
            Thread.Sleep(200);
        } while (wait.Elapsed < TimeSpan.FromSeconds(6));
        return DeviceChanged;
    }

    static bool IsBundledVersion(string instance)
    {
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}");
        if (device?.GetValue("Driver") is not string identifier) return false;
        using var package = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{identifier}");
        return Equals(package?.GetValue("DriverVersion"), "11.30.4.434");
    }

    internal static int ReplaceAndApply(string settings, XDocument document, Func<int> apply, Func<bool> restore, bool gpuOnly)
    {
        var existing = File.Exists(settings);
        if (gpuOnly && !existing) return 13;
        var temporary = settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = settings + "." + Guid.NewGuid().ToString("N") + ".bak";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                document.Save(output, SaveOptions.DisableFormatting);
            if (existing) File.Replace(temporary, settings, backup);
            else File.Move(temporary, settings);
            int result;
            try { result = apply(); }
            catch (Exception) { result = DeviceChanged; }
            if (result == 0 || !gpuOnly && result == 3010)
            {
                PruneBackups(settings, keep: 5, backup);
                return result;
            }
            try
            {
                if (existing)
                {
                    File.Copy(backup, temporary);
                    File.Replace(temporary, settings, null);
                }
                else File.Delete(settings);
                if (restore()) return gpuOnly ? GpuFailed : result;
            }
            catch (Exception) { }
            return gpuOnly ? GpuRestoreFailed : RestoreFailed;
        }
        finally { try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    internal static void ApplyGpuPreference(XDocument document, string? friendlyName)
    {
        if (friendlyName != null && !HostGpuPolicy.ValidName(friendlyName)) throw new ArgumentException("Invalid DXGI adapter name.", nameof(friendlyName));
        var root = document.Element("vdd_settings");
        if (root?.Element("monitors")?.Element("count") == null || root.Element("resolutions") == null)
            throw new InvalidDataException("Unexpected virtual display driver configuration.");
        root.Elements("gpu").Remove();
        if (friendlyName != null) root.Element("monitors")!.AddAfterSelf(new XElement("gpu", new XElement("friendlyname", friendlyName)));
    }

    static void PruneBackups(string settings, int keep, string latest)
    {
        try
        {
            var dir = Path.GetDirectoryName(settings);
            var prefix = Path.GetFileName(settings) + ".";
            if (dir is null || !Directory.Exists(dir)) return;
            var backups = Directory.EnumerateFiles(dir, prefix + "*.bak")
                .Where(path => path != latest).OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(keep - 1);
            foreach (var old in backups) try { File.Delete(old); } catch (IOException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void Apply(XDocument document, int count, IReadOnlyList<Mode>? modes=null)
    {
        var root = document.Element("vdd_settings");
        var countElement = root?.Element("monitors")?.Element("count");
        var resolutions = root?.Element("resolutions");
        if (countElement is null || resolutions is null) throw new InvalidDataException("Unexpected virtual display driver configuration.");
        if (!int.TryParse(countElement.Value, out var prior) || prior < count) countElement.SetValue(count);
        foreach(var desired in (modes??[]).Append(new Mode(1280,720,60)).Distinct())
        {
            if(resolutions.Elements("resolution").Any(mode=>(int?)mode.Element("width")==desired.Width&&
                (int?)mode.Element("height")==desired.Height&&(double?)mode.Element("refresh_rate")==desired.Rate))continue;
            resolutions.Add(new XElement("resolution", new XElement("width",desired.Width),new XElement("height",desired.Height),new XElement("refresh_rate",desired.Rate)));
        }
    }

    // Run in the same interactive, elevated setup process that enabled this one disabled adapter.
    // Do not leave a newly enabled invisible primary behind if Windows rejects its layout.
    static int EnableForDesktop(string instance,string primary,int count)
    {
        if(WindowsDisplay.DriverStatus(instance)!=WindowsDisplay.DriverState.Disabled)return DeviceChanged;
        return RunEnableTransaction(()=>ChangeDevice(instance,"/enable-device"),Verify,RestoreDisabled);

        bool Verify()
        {
            var wait=Stopwatch.StartNew();
            int RemainingAttempts() => Math.Clamp((int)Math.Ceiling((10_000 - wait.ElapsedMilliseconds) / 200.0), 1, 12);
            while(wait.Elapsed<TimeSpan.FromSeconds(10))
            {
                if(WindowsDisplay.DriverStatus(instance)==WindowsDisplay.DriverState.Ready)
                {
                    try
                    {
                        WindowsDisplay.EnsurePhysicalPrimary(primary,afterDriverChange:true,maxAttempts:RemainingAttempts()).GetAwaiter().GetResult();
                        if(HasOriginalPrimary(primary))
                        {
                            WindowsDisplay.TryEnableVirtualDisplays(count);
                            if(wait.Elapsed>=TimeSpan.FromSeconds(10))break;
                            WindowsDisplay.EnsurePhysicalPrimary(primary,maxAttempts:RemainingAttempts()).GetAwaiter().GetResult();
                            if(HasOriginalPrimary(primary) && WindowsDisplay.FindVirtualDisplays(false).Count>=count)return true;
                        }
                    }
                    catch(InvalidOperationException) { }
                }
                Thread.Sleep(200);
            }
            return false;
        }

        bool RestoreDisabled()
        {
            if(WindowsDisplay.DriverStatus(instance)==WindowsDisplay.DriverState.Disabled)return true;
            if(ChangeDevice(instance,"/disable-device")!=0)return false;
            return SpinWait.SpinUntil(()=>WindowsDisplay.DriverStatus(instance)==WindowsDisplay.DriverState.Disabled,2000);
        }

        static bool HasOriginalPrimary(string monitor) => WindowsDisplay.FindPhysicalDisplays(false)
            .Any(p=>p.Primary && StringComparer.OrdinalIgnoreCase.Equals(p.MonitorId,monitor));
    }

    internal static int RunEnableTransaction(Func<int> enable,Func<bool> verify,Func<bool> restore)
    {
        var result=ActivationFailed;
        try
        {
            result=enable();
            if(result==3010)return result;
            if(result==0 && verify())return 0;
        }
        catch(Exception) { /* Any verification failure requires restoring the disabled state. */ }
        try { if(!restore())return RestoreFailed; }
        catch(Exception error) when(error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return RestoreFailed; }
        return result==0 ? ActivationFailed : result;
    }

    static int ChangeDevice(string instance,string action)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(instance);
        using var process = Process.Start(start);
        if (process is null) return 13;
        if (process.WaitForExit(16_000)) return process.ExitCode;
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(1000); } } catch { }
        return 1460;
    }
}
