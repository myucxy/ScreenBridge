using System.Diagnostics;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace ScreenBridge;

static class VirtualDisplaySetup
{
    internal const string Switch = "--configure-screenbridge-virtual-display-count";

    internal static bool TryParseMode(string value,out Mode mode)
    {
        mode=new(0,0,0);
        var parts=value.Split(['x','@']);
        if(parts.Length!=3||!int.TryParse(parts[0],out var width)||!int.TryParse(parts[1],out var height)||!int.TryParse(parts[2],out var hz)||
            width is <640 or >3840||height is <480 or >2160||hz is <24 or >75||(width&1)!=0||(height&1)!=0)return false;
        mode=new(width,height,hz);
        return true;
    }

    static string ConfigurationDirectory()
    {
        using var registry = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver");
        return registry?.GetValue("VDDPATH") as string ?? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "VirtualDisplayDriver");
    }

    internal static int ConfiguredCapacity()
    {
        try
        {
            var file=Path.Combine(ConfigurationDirectory(),"vdd_settings.xml");
            return File.Exists(file)?(int?)XDocument.Load(file).Root?.Element("monitors")?.Element("count")??0:0;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Xml.XmlException or FormatException or OverflowException) { return 0; }
    }

    internal static int Configure(int count, IReadOnlyList<Mode>? modes=null)
    {
        if (count is < 1 or >= DisplayLayoutPlan.MaximumOutputs) return 87;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
        using var handle = new Mutex(false, @"Global\ScreenBridgeVirtualDisplaySetup");
        try
        {
            if (!handle.WaitOne(TimeSpan.FromSeconds(8))) return 1618;
        }
        catch (AbandonedMutexException) { }

        try
        {
            var instances = WindowsDisplay.InstalledDriverDevices().ToArray();
            if (instances.Length != 1 || !IsBundledVersion(instances[0])) return 1168;
            var directory = Path.GetFullPath(ConfigurationDirectory());
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) return 13;
            for (var folder = new DirectoryInfo(directory); folder != null; folder = folder.Parent)
            {
                if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0) return 13;
            }
            Directory.CreateDirectory(directory);
            var settings = Path.Combine(directory, "vdd_settings.xml");
            for (var folder = new DirectoryInfo(Path.GetDirectoryName(settings)!); folder != null; folder = folder.Parent)
            {
                if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return 13;
            }
            if (File.Exists(settings) && (File.GetAttributes(settings) & FileAttributes.ReparsePoint) != 0) return 13;
            return UpdateAndRestart(settings, instances[0], count, modes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            return 13;
        }
        finally { handle.ReleaseMutex(); }
    }

    static bool IsBundledVersion(string instance)
    {
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}");
        if (device?.GetValue("Driver") is not string identifier) return false;
        using var package = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{identifier}");
        return Equals(package?.GetValue("DriverVersion"), "11.30.4.434");
    }

    static int UpdateAndRestart(string settings, string instance, int count,IReadOnlyList<Mode>? modes)
    {
        var existing = File.Exists(settings);
        var document = existing ? XDocument.Load(settings) : new XDocument(new XElement("vdd_settings",
            new XElement("monitors", new XElement("count", 1)), new XElement("resolutions",
            new XElement("resolution", new XElement("width", 1920), new XElement("height", 1080), new XElement("refresh_rate", 60)))));
        Apply(document, count, modes);
        var temporary = settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = settings + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + ".bak";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                document.Save(output);
            if (existing) File.Replace(temporary, settings, backup);
            else File.Move(temporary, settings);
            var result = Restart(instance);
            if (result is 0 or 3010)
            {
                PruneBackups(settings, keep: 5);
                return result;
            }
            if (existing)
            {
                File.Copy(backup, temporary);
                File.Replace(temporary, settings, null);
            }
            else File.Delete(settings);
            Restart(instance);
            return result;
        }
        finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
    }

    static void PruneBackups(string settings, int keep)
    {
        try
        {
            var dir = Path.GetDirectoryName(settings);
            var prefix = Path.GetFileName(settings) + ".";
            if (dir is null || !Directory.Exists(dir)) return;
            var backups = Directory.EnumerateFiles(dir, prefix + "*.bak")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(keep);
            foreach (var old in backups) try { File.Delete(old); } catch (IOException) { }
        }
        catch (IOException) { }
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

    static int Restart(string instance)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("/restart-device");
        start.ArgumentList.Add(instance);
        using var process = Process.Start(start);
        if (process is null) return 13;
        if (process.WaitForExit(16_000)) return process.ExitCode;
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(1000); } } catch { }
        return 1460;
    }
}
