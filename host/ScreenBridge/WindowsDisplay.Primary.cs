using System.Runtime.InteropServices;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static partial class WindowsDisplay
{
    const string MttPath = @"\\?\DISPLAY#MTT1337#";
    internal sealed record PrimaryPath(string Monitor, Rectangle Bounds, bool Primary, bool Virtual);

    // A single translation keeps all the user's relative positions, including negative coordinates.
    // Never promote an arbitrary display by number, size, adapter order or enumeration order.
    internal static PrimaryPath[]? PlanPhysicalPrimary(PrimaryPath[] current, string? previous)
    {
        if (current.Length < 2 || current.Count(p => p.Primary) != 1 || !current.Any(p => p.Primary && p.Virtual) ||
            current.Any(p => string.IsNullOrWhiteSpace(p.Monitor) || p.Bounds.Width <= 0 || p.Bounds.Height <= 0 ||
                p.Primary != (p.Bounds.Location == Point.Empty)) ||
            current.DistinctBy(p => p.Monitor, StringComparer.OrdinalIgnoreCase).Count() != current.Length) return null;
        var matches = current.Where(p => !p.Virtual && (previous is null ||
            StringComparer.OrdinalIgnoreCase.Equals(p.Monitor, previous))).ToArray();
        if (matches.Length != 1) return null;
        var anchor = matches[0];
        var result = new PrimaryPath[current.Length];
        for (var i = 0; i < current.Length; ++i)
        {
            var p = current[i];
            var x = (long)p.Bounds.X - anchor.Bounds.X;
            var y = (long)p.Bounds.Y - anchor.Bounds.Y;
            if (x < int.MinValue || x + p.Bounds.Width > int.MaxValue ||
                y < int.MinValue || y + p.Bounds.Height > int.MaxValue) return null;
            var bounds = new Rectangle((int)x, (int)y, p.Bounds.Width, p.Bounds.Height);
            for (var j = 0; j < i; ++j) if (bounds.IntersectsWith(result[j].Bounds)) return null;
            result[i] = p with { Primary = p == anchor, Bounds = bounds };
        }
        return result;
    }

    // DISPLAYCONFIG_MODE_INFO contains a 48-byte union. Preserve target timings and pixel format verbatim.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct ActiveMode
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public uint AdapterLow;
        [FieldOffset(12)] public uint AdapterHigh;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
    }

    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] pathData,
        ref uint modes, [Out] ActiveMode[] modeData, IntPtr topology);
    [DllImport("user32.dll")]
    static extern int SetDisplayConfig(uint paths, [In] DisplayPath[] pathData, uint modes,
        [In] ActiveMode[] modeData, uint flags);

    static bool ReadPrimaryPaths(out PrimaryPath[] paths)
    {
        paths = [];
        var active = new List<PrimaryPath>();
        foreach (var device in AllDisplayDevices().Where(d => (d.Flags & 1) != 0))
        {
            if ((device.Flags & (8 | 0x04000000)) != 0 || MonitorId(device.Name) is not { } monitor) return false;
            var vdd = IsWyseDriver(device.Id, device.Caption);
            if (vdd != monitor.StartsWith(MttPath, StringComparison.OrdinalIgnoreCase) ||
                !vdd && (!device.Id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                    !monitor.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase))) return false;
            var mode = EmptyMode();
            if (!EnumDisplaySettings(device.Name, -1, ref mode)) return false;
            active.Add(new(monitor, new(mode.X, mode.Y, (int)mode.Width, (int)mode.Height), (device.Flags & 4) != 0, vdd));
        }
        paths = active.OrderBy(p => p.Monitor, StringComparer.OrdinalIgnoreCase).ToArray();
        return true;
    }

    static bool SetPhysicalPrimary(PrimaryPath[] before, PrimaryPath[] after, bool validateOnly)
    {
        const uint active = 2, supplied = 0x20, validate = 0x40, apply = 0x80;
        if (GetDisplayConfigBufferSizes(active, out var pc, out var mc) != 0 || pc == 0 || mc == 0) return false;
        var paths = new DisplayPath[pc];
        var modes = new ActiveMode[mc];
        if (QueryDisplayConfig(active, ref pc, paths, ref mc, modes, 0) != 0 || pc != before.Length) return false;
        var used = new HashSet<int>();
        var sources = new HashSet<(uint, uint, uint)>();
        for (var i = 0; i < pc; ++i)
        {
            var path = paths[i];
            if (path.SourceMode >= mc || !sources.Add((path.SourceAdapterLow, path.SourceAdapterHigh, path.SourceId))) return false;
            var name = new TargetName { Type = 2, Size = (uint)Marshal.SizeOf<TargetName>(), Adapter = path.Target.Adapter, Id = path.Target.Id };
            if (DisplayConfigGetDeviceInfo(ref name) != 0) return false;
            var index = Array.FindIndex(before, p => StringComparer.OrdinalIgnoreCase.Equals(p.Monitor, name.MonitorPath));
            if (index < 0 || !used.Add(index)) return false;
            ref var source = ref modes[path.SourceMode];
            var old = before[index].Bounds;
            if (source.Type != 1 || source.Id != path.SourceId || source.AdapterLow != path.SourceAdapterLow ||
                source.AdapterHigh != path.SourceAdapterHigh || source.X != old.X || source.Y != old.Y ||
                source.Width != old.Width || source.Height != old.Height) return false;
            source.X = after[index].Bounds.X;
            source.Y = after[index].Bounds.Y;
        }
        // No SDC_ALLOW_CHANGES or SDC_SAVE_TO_DATABASE. Windows must accept this exact active topology.
        if (SetDisplayConfig(pc, paths, mc, modes, supplied | validate) != 0) return false;
        if (validateOnly) return true;
        if (!ReadPrimaryPaths(out var latest) || !before.SequenceEqual(latest)) return false;
        return SetDisplayConfig(pc, paths, mc, modes, supplied | apply) == 0;
    }

    internal static bool ValidateCurrentPaths() => ReadPrimaryPaths(out var paths) && SetPhysicalPrimary(paths, paths, true);

    internal static bool VirtualPrimary() => VirtualDevices().Any(d => (d.Flags & 5) == 5);

    // A temporary SetDisplayConfig repair can be undone when a later GDI mode commit
    // reloads the saved primary. Pin the live physical origin in that same commit.
    internal static bool NeedsPrimaryStage(PhysicalTarget primary, Point? savedOrigin) =>
        primary.Primary && primary.Bounds.Location == Point.Empty && !string.IsNullOrWhiteSpace(primary.MonitorId) &&
        savedOrigin is { } saved && saved != Point.Empty;

    static bool StagePhysicalOrigin(PhysicalTarget primary, out (string Name, DevMode Mode)? priorRegistry)
    {
        priorRegistry = null;
        if (!primary.Primary || primary.Bounds.Location != Point.Empty ||
            !StringComparer.OrdinalIgnoreCase.Equals(primary.MonitorId, MonitorId(primary.Name))) return false;
        var saved = EmptyMode();
        if (!EnumDisplaySettings(primary.Name, -2, ref saved) || !NeedsPrimaryStage(primary, new Point(saved.X, saved.Y))) return true;
        var live = EmptyMode();
        if (!EnumDisplaySettings(primary.Name, -1, ref live) || live.Width == 0 || live.Height == 0) return false;
        const uint position = 0x20, pelsWidth = 0x80000, pelsHeight = 0x100000, frequency = 0x400000, setPrimary = 0x10, test = 2, stage = 0x10000001;
        var origin = EmptyMode();
        origin.X = 0; origin.Y = 0;
        origin.Width = live.Width; origin.Height = live.Height; origin.Frequency = live.Frequency;
        origin.Fields = position | pelsWidth | pelsHeight | frequency;
        if (ChangeDisplaySettingsEx(primary.Name, ref origin, 0, test | setPrimary, 0) != 0) return false;
        if (ChangeDisplaySettingsEx(primary.Name, ref origin, 0, stage | setPrimary, 0) != 0) return false;
        var restore = EmptyMode();
        restore.X = saved.X; restore.Y = saved.Y;
        restore.Width = saved.Width > 0 ? saved.Width : live.Width;
        restore.Height = saved.Height > 0 ? saved.Height : live.Height;
        restore.Frequency = saved.Frequency > 0 ? saved.Frequency : live.Frequency;
        restore.Fields = position | pelsWidth | pelsHeight | frequency;
        priorRegistry = (primary.Name, restore);
        return true;
    }

    internal static Target? UniqueSecondary(Target expected, IReadOnlyList<Target> active) =>
        FindLayoutTarget(expected.MonitorId, null, active) is {} target && target.Bounds.Location!=Point.Empty ? target : null;

    // Windows can recycle DISPLAYn during a topology commit. A name may only
    // identify a legacy layout that never supplied a monitor path.
    internal static Target? FindLayoutTarget(string? monitorId, string? legacyName, IReadOnlyList<Target> active)
    {
        var byPath=!string.IsNullOrWhiteSpace(monitorId);
        if (!byPath && string.IsNullOrWhiteSpace(legacyName)) return null;
        Target? found=null;
        foreach(var item in active)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(byPath?item.MonitorId:item.Name,byPath?monitorId:legacyName))continue;
            // A newly created virtual display may still need to be positioned.
            // Only capture/touch (UniqueSecondary) must reject the origin.
            if(found!=null)return null;
            found=item;
        }
        return found;
    }

    internal static Target? VerifiedSecondary(Target expected, IReadOnlyList<Target> active) =>
        UniqueSecondary(expected, active) is { } target && StringComparer.OrdinalIgnoreCase.Equals(target.Name, expected.Name) ? target : null;

    internal static Target? VerifiedCaptureSecondary(Target expected, IReadOnlyList<Target> active,
        Guid captureId, SetupPayload.DisplayOutput[] outputs) =>
        UniqueSecondary(expected, active) is { } target && SetupPayload.FindOutput(outputs,target.MonitorId,target.Name)==captureId ? target : null;

    internal static async Task VerifyPhysicalAnchor(string? original)
    {
        if(string.IsNullOrWhiteSpace(original))throw PrimaryUnavailable();
        await EnsurePhysicalPrimary(original);
        if(!FindPhysicalDisplays(false).Any(p=>p.Primary && p.Bounds.Location==Point.Empty &&
            StringComparer.OrdinalIgnoreCase.Equals(p.MonitorId,original)))throw PrimaryUnavailable();
    }

    internal static async Task<bool> EnsurePhysicalPrimary(string? previous = null, bool afterDriverChange = false, int maxAttempts = 12)
    {
        if (!afterDriverChange && !VirtualPrimary()) return false;
        if (System.Diagnostics.Process.GetCurrentProcess().SessionId == 0) throw PrimaryUnavailable();
        PrimaryPath[]? expected = null;
        for (var attempt = 0; attempt < Math.Max(1, maxAttempts); ++attempt)
        {
            if (attempt != 0) await Task.Delay(200);
            if (!VirtualPrimary())
            {
                if (expected != null)
                {
                    if (!ReadPrimaryPaths(out var actual)) continue;
                    var plannedPrimary = expected.FirstOrDefault(p => p.Bounds.Location == Point.Empty && !p.Virtual);
                    var actualPrimary = actual.FirstOrDefault(p => p.Bounds.Location == Point.Empty && !p.Virtual);
                    var primaryMatched = plannedPrimary is not null && actualPrimary is not null &&
                        StringComparer.OrdinalIgnoreCase.Equals(plannedPrimary.Monitor, actualPrimary.Monitor);
                    var noOverlap = actual.All(a => a.Bounds.Width > 0 && a.Bounds.Height > 0) &&
                        !actual.Where((a, i) => actual.Skip(i + 1).Any(b => a.Bounds.IntersectsWith(b.Bounds))).Any();
                    if (!primaryMatched || !noOverlap) continue;
                    MultiDisplay.InvalidateTopologyCache();
                    return true;
                }
                if (!afterDriverChange || attempt >= 3 && FindPhysicalDisplays(false).Any(p => p.Primary)) return false;
                continue;
            }
            // If PnP settling flipped primary back to virtual, clear previous plan and re-plan from live paths.
            if (expected != null) expected = null;
            if (!ReadPrimaryPaths(out var current)) continue;
            var plan = PlanPhysicalPrimary(current, previous);
            if (plan == null || !SetPhysicalPrimary(current, plan, false)) continue;
            MultiDisplay.InvalidateTopologyCache();
            expected = plan;
        }
        throw PrimaryUnavailable();
    }

    internal static InvalidOperationException PrimaryUnavailable() => new(Text(
        "无法安全恢复实体主屏。请在 Windows 显示设置中选择实体屏，设为主显示器并使用扩展模式，然后重试。",
        "Could not safely restore the physical primary display. Set it as the main display in Windows, choose Extend, then retry."));
}
