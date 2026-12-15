using System.Xml;
using System.Xml.Linq;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static partial class WindowsDisplay
{
    internal sealed record GpuDiagnostics(string Summary, string? Preference, DesktopGpuOption[] Options, string? Recommended);

    internal static string? ReadGpuPreference(string file)
    {
        try { return PreferenceFrom(VirtualDisplaySetup.LoadSettings(file, diagnostic:true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException) { return null; }
    }

    static string? PreferenceFrom(XDocument document)
    {
        var names = document.Element("vdd_settings")?.Elements("gpu").Elements("friendlyname").ToArray();
        if (names is not [{ HasElements:false } name]) return null;
        // Diagnostic reads keep the raw text, even for externally padded driver names.
        var value = name.Value;
        return value.Length is > 0 and <= 128 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) ? value : null;
    }

    static (string? Name, string Label) ConfiguredGpu()
    {
        try
        {
            var path = VirtualDisplaySetup.CheckedSettingsPath(VirtualDisplaySetup.ConfigurationDirectory());
            if (path != null && File.Exists(path))
            {
                var document = VirtualDisplaySetup.LoadSettings(path, diagnostic:true);
                if (PreferenceFrom(document) is { } name) return (name, name);
                if (document.Element("vdd_settings")?.Element("gpu") == null && document.Root?.Name == "vdd_settings")
                    return (null, Text("驱动默认", "Driver default"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        return (null, Text("未知", "Unknown"));
    }

    // Match the active output before deduplication. Never infer ownership from the XML or adapter order.
    internal static string? OutputOwner(IEnumerable<DxgiInventory.Adapter> hardware, string display) =>
        hardware.Where(a => !a.Software && a.Outputs.Contains(display, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray()
            is [var match] ? match.Name : null;

    internal static string GpuSummary() => ReadGpuDiagnostics().Summary;

    internal static GpuDiagnostics ReadGpuDiagnostics()
    {
        var unknown = Text("未知", "Unknown");
        var preference = ConfiguredGpu();
        var owner = unknown;
        HostGpuAdapter[] adapters = [];
        try
        {
            var hardware = DxgiInventory.Read();
            adapters = HostGpuPolicy.Classify(hardware, HardwareEncoders.H264Vendors());
            var virtuals = VirtualDevices().Where(d => (d.Flags & 1) != 0).Select(d => d.Name).ToArray();
            owner = virtuals.Length == 0 ? Text("无活动虚拟屏", "no active virtual display") : string.Join(", ", virtuals.Select(name =>
                $"{Path.GetFileName(name)} → {OutputOwner(hardware, name) ?? unknown}"));
        }
        catch (Exception) { /* Keep Settings available when DXGI or the display driver is unavailable. */ }
        var integrated = HostGpuPolicy.Resolve("integrated", adapters);
        var discrete = HostGpuPolicy.Resolve("discrete", adapters);
        var options = adapters.Select(a => new DesktopGpuOption(a.Name, a.Kind == HostGpuKind.Discrete, a.HasHardwareEncoder,
            a.Selectable, a.Name == integrated ? "integrated" : a.Name == discrete ? "discrete" : null)).ToArray();
        return new($"{owner} · {Text("驱动偏好", "Driver preference")} {preference.Label}", preference.Name,
            options, HostGpuPolicy.Resolve("auto", adapters));
    }
}
