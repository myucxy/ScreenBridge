using System.Runtime.InteropServices;

namespace ScreenBridge;

internal enum HostGpuKind { Integrated, Discrete }

internal sealed record HostGpuAdapter(string Name, string VendorId, string DeviceId, ulong DedicatedMiB,
    HostGpuKind Kind, bool HasHardwareEncoder, bool UniqueName)
{
    internal bool Selectable => UniqueName && HostGpuPolicy.ValidName(Name);
}

internal static class HostGpuPolicy
{
    internal static bool ValidName(string name)
    {
        if (name.Length is 0 or > 128 || name.Trim() != name || name.Any(char.IsControl)) return false;
        try { System.Xml.XmlConvert.VerifyXmlChars(name); return true; }
        catch (System.Xml.XmlException) { return false; }
    }

    internal static HostGpuAdapter[] Classify(IEnumerable<DxgiInventory.Adapter> inventory, IEnumerable<string> h264Vendors)
    {
        var vendors = h264Vendors.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The driver compares friendly names case-insensitively. Retain the original DXGI spelling.
        var hardware = inventory.Where(a => !a.Software).GroupBy(a =>
            (a.VendorId.ToUpperInvariant(), a.DeviceId.ToUpperInvariant(), a.Name.ToUpperInvariant()))
            .Select(group => group.OrderByDescending(a => a.DedicatedMiB).ThenBy(a => a.Name, StringComparer.Ordinal).First()).ToArray();
        return hardware.Select(a => new HostGpuAdapter(a.Name, a.VendorId, a.DeviceId, a.DedicatedMiB,
            a.VendorId.Equals("10DE", StringComparison.OrdinalIgnoreCase) || a.DedicatedMiB > 512 ? HostGpuKind.Discrete : HostGpuKind.Integrated,
            vendors.Contains(a.VendorId), hardware.Count(b => StringComparer.OrdinalIgnoreCase.Equals(a.Name, b.Name)) == 1)).ToArray();
    }

    static IOrderedEnumerable<HostGpuAdapter> Ranked(IReadOnlyList<HostGpuAdapter> adapters) => adapters
        .Where(a => a.Selectable).OrderByDescending(a => a.HasHardwareEncoder)
        .ThenByDescending(a => a.Kind == HostGpuKind.Discrete).ThenByDescending(a => a.DedicatedMiB)
        .ThenBy(a => a.Name, StringComparer.Ordinal).ThenBy(a => a.VendorId, StringComparer.Ordinal).ThenBy(a => a.DeviceId, StringComparer.Ordinal);

    internal static HostGpuAdapter? RecommendAutoRenderGpu(IReadOnlyList<HostGpuAdapter> adapters) =>
        Ranked(adapters).FirstOrDefault(a => a.HasHardwareEncoder);

    internal static string? Resolve(string mode, IReadOnlyList<HostGpuAdapter> adapters) => mode switch
    {
        "auto" => RecommendAutoRenderGpu(adapters)?.Name,
        "integrated" => Ranked(adapters).FirstOrDefault(a => a.Kind == HostGpuKind.Integrated)?.Name,
        "discrete" => Ranked(adapters).FirstOrDefault(a => a.Kind == HostGpuKind.Discrete)?.Name,
        "default" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    internal static string? FreshInstallPreference(IReadOnlyList<HostGpuAdapter> adapters)
    {
        var best = RecommendAutoRenderGpu(adapters);
        // MttVDD's sort has no tie breaker. Leave its default alone for any joint maximum.
        return best != null && adapters.Any(a => a.DedicatedMiB > best.DedicatedMiB) ? best.Name : null;
    }

    internal static HostGpuAdapter[] Read()
    {
        try { return Classify(DxgiInventory.Read(), HardwareEncoders.H264Vendors()); }
        catch (Exception) { return []; }
    }
}

// MF registers vendor-level transforms. Never activate an encoder or infer the actual Sunshine path here.
internal static class HardwareEncoders
{
    [StructLayout(LayoutKind.Sequential)]
    struct RegisterType { public Guid Major, Subtype; }

    [DllImport("mfplat.dll", ExactSpelling = true)] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] static extern int MFShutdown();
    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFTEnumEx(Guid category, uint flags, IntPtr input, in RegisterType output, out IntPtr items, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetAllocatedString(IntPtr instance, in Guid key, out IntPtr value, out uint length);

    internal static string? VendorId(string? value) => value is { Length: 8 } &&
        value.StartsWith("VEN_", StringComparison.OrdinalIgnoreCase) && value[4..].All(char.IsAsciiHexDigit)
        ? value[4..].ToUpperInvariant() : null;

    internal static string[] H264Vendors()
    {
        try
        {
            if (MFStartup(0x00020070, 1) < 0) return []; // MF_VERSION, MFSTARTUP_LITE
            try { return Enumerate(); }
            finally { MFShutdown(); }
        }
        catch (Exception) { return []; } // Windows N, unavailable DLLs, or a broken registration.
    }

    static string[] Enumerate()
    {
        var category = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a"); // MFT_CATEGORY_VIDEO_ENCODER
        var vendorKey = new Guid("3aecb0cc-035b-4bcc-8185-2b8d551ef3af"); // MFT_ENUM_HARDWARE_VENDOR_ID_Attribute
        var output = new RegisterType { Major = new("73646976-0000-0010-8000-00aa00389b71"), Subtype = new("34363248-0000-0010-8000-00aa00389b71") };
        const uint hardware = 0x04, sortAndFilter = 0x40;
        IntPtr items = IntPtr.Zero;
        uint count = 0;
        var vendors = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            Marshal.ThrowExceptionForHR(MFTEnumEx(category, hardware | sortAndFilter, IntPtr.Zero, in output, out items, out count));
            if (items == IntPtr.Zero) return [];
            for (var i = 0; i < count; i++)
            {
                var activate = Marshal.ReadIntPtr(items, i * IntPtr.Size);
                if (activate == IntPtr.Zero) continue;
                // IMFActivate inherits IMFAttributes. GetAllocatedString is slot 13 including IUnknown.
                var get = Marshal.GetDelegateForFunctionPointer<GetAllocatedString>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(activate), 13 * IntPtr.Size));
                IntPtr value = IntPtr.Zero;
                try
                {
                    if (get(activate, in vendorKey, out value, out var length) >= 0 && value != IntPtr.Zero && length == 8 &&
                        VendorId(Marshal.PtrToStringUni(value, (int)length)) is { } vendor) vendors.Add(vendor);
                }
                finally { Marshal.FreeCoTaskMem(value); }
            }
            return [..vendors];
        }
        finally
        {
            if (items != IntPtr.Zero)
            {
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var activate = Marshal.ReadIntPtr(items, i * IntPtr.Size);
                        if (activate != IntPtr.Zero) Marshal.Release(activate);
                    }
                }
                finally { Marshal.FreeCoTaskMem(items); }
            }
        }
    }
}
