using Microsoft.Win32;
using System.Text.Json;

namespace ScreenBridge;

sealed record OutputSelection(string Connector, string? Edid, string? RegionId=null)
{
    internal static OutputSelection From(DisplayInfo display) => new(display.Connector, display.EdidSha256,display.RegionId);

    internal DisplayInfo? Resolve(IReadOnlyList<DisplayInfo> displays)
    {
        if(RegionId is not null)return displays.FirstOrDefault(display=>display.RegionId==RegionId && display.Connector==Connector && StringComparer.OrdinalIgnoreCase.Equals(display.EdidSha256,Edid));
        var exact=displays.FirstOrDefault(display=>display.RegionId is null && display.Connector==Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(display.EdidSha256,Edid));
        if(exact is not null || string.IsNullOrEmpty(Edid))return exact;
        var matches=displays.Where(display=>display.RegionId is null && !display.SharedEdid&&StringComparer.OrdinalIgnoreCase.Equals(display.EdidSha256,Edid)).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
}

sealed record ReceiverPreferences(OutputSelection[]? Selected = null, bool ResumeAtSignIn = false,
    bool ResumeRequested = false, bool FollowWindows = true, bool Experimental = false, DisplaySplitPlan[]? SplitPlans = null,
    bool UseSplit = false, DisplaySplitPlan? ActiveSplitPlan = null)
{
    DisplayInfo[] EligiblePhysical(BoxStatus status)
    {
        var occupied = (status.Outputs ?? [])
            .Where(o => o.Occupied || StringComparer.Ordinal.Equals(o.State, "in_use"))
            .Select(o => o.Connector)
            .ToHashSet(StringComparer.Ordinal);
        var connected=status.SelectableDisplays.Where(display=>display.Modes is {Length:>0} && !occupied.Contains(display.Connector)&&display.Connector!=status.Config?.Rotating).ToArray();
        if(Selected is null)return connected.Where(display=>display.RegionId is null).ToArray();
        var selected=Selected.Select(selection=>selection.Resolve(connected)).OfType<DisplayInfo>().ToHashSet();
        return connected.Where(selected.Contains).ToArray();
    }

    internal DisplaySplitPlan? RequestedSplit(BoxStatus status) => UseSplit&&status.SplitPlayback&&!status.UsesPublishedLayout
        ? (ActiveSplitPlan is { } active ? [active] : SplitPlans ?? [])
            .FirstOrDefault(plan=>(plan.ColumnWeights.Length>1||plan.RowWeights.Length>1)&&
                EligiblePhysical(status).Count(plan.Matches)==1) : null;

    internal DisplayInfo[] Eligible(BoxStatus status)
    {
        var physical=EligiblePhysical(status);
        if(RequestedSplit(status) is not { } plan)return physical;
        var parent=physical.First(plan.Matches);
        try
        {
            var selected=plan.Calculate(parent.Current).Where(region=>region.Selected).ToArray();
            if(selected.Length is <1 or >2||selected.Any(r=>!r.ModeSupported||
                Math.Max(r.Width,r.Height)>Math.Max(status.SplitWidthLimit,status.SplitHeightLimit)||
                Math.Min(r.Width,r.Height)>Math.Min(status.SplitWidthLimit,status.SplitHeightLimit)))return [];
            return selected.Select(r=>{
                var mode=new Mode(r.Width,r.Height,plan.RegionRate(parent.Current.Rate));
                return new DisplayInfo($"{parent.Connector}~{r.Id}",(int)Math.Round((double)parent.WidthMm*r.Width/parent.Current.Width),
                    (int)Math.Round((double)parent.HeightMm*r.Height/parent.Current.Height),mode,[mode],Active:true,X:r.X,Y:r.Y,
                    EdidSha256:parent.EdidSha256,Number:r.Id,SharedEdid:true,Parent:parent.Connector);
            }).ToArray();
        }
        catch(ArgumentException){return [];}
    }

    internal bool MatchesAppliedSplit(BoxStatus status) => RequestedSplit(status) is null
        ? status.SplitDisplays is not {Length:>0}
        : status.SplitDisplays is {Length:>0} confirmed && Eligible(status).Select(d=>(d.Connector,d.Current,d.X,d.Y))
            .SequenceEqual(confirmed.Select(d=>(d.Connector,d.Current,d.X,d.Y)));

    internal bool Resume => ResumeAtSignIn && ResumeRequested;
}

sealed class ReceiverPreferenceStore(string settings)
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long LastWriteUtcTicks, long Length, ReceiverPreferences Value)> _cache = new(StringComparer.OrdinalIgnoreCase);

    string LegacyPath(System.Net.IPAddress address) => Path.Combine(settings, "receivers", address.ToString(), "preferences.json");
    string PathFor(BoxClient receiver) => Path.Combine(settings, "receiver-plans", receiver.Fingerprint + ".json");

    static ReceiverPreferences ReadFile(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<ReceiverPreferences>(File.ReadAllText(path)) ?? new() : new();

    internal ReceiverPreferences Read(BoxClient receiver)
    {
        var path = PathFor(receiver);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _cache.TryRemove(path, out _);
            return new();
        }
        var ticks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtcTicks == ticks && cached.Length == length)
            return cached.Value;
        var value = JsonSerializer.Deserialize<ReceiverPreferences>(File.ReadAllText(path)) ?? new();
        _cache[path] = (ticks, length, value);
        return value;
    }
    internal bool HasLegacy(BoxClient receiver) => !File.Exists(PathFor(receiver)) && File.Exists(LegacyPath(receiver.Address));

    internal bool AdoptLegacy(BoxClient receiver)
    {
        if(!HasLegacy(receiver))return true;
        var path=LegacyPath(receiver.Address);
        ReceiverPreferences legacy;
        try { legacy=ReadFile(path); }
        catch(JsonException)
        {
            ArchiveUnverifiedLegacy(receiver);
            return false;
        }
        Save(receiver,legacy);
        File.Move(path,path+".migrated-"+receiver.Fingerprint,overwrite:true);
        return true;
    }

    internal void ArchiveUnverifiedLegacy(BoxClient receiver)
    {
        var path=LegacyPath(receiver.Address);
        if(File.Exists(path))File.Move(path,path+".previous-"+Guid.NewGuid().ToString("N"));
    }

    internal void Save(BoxClient receiver, ReceiverPreferences preferences)
    {
        var path = PathFor(receiver);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, preferences);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite:true);
            _cache.TryRemove(path, out _);
        }
        finally { File.Delete(temporary); }
    }

    internal ReceiverPreferences ReadForExplicitConnection(BoxClient receiver)
    {
        try { return Read(receiver); }
        catch (JsonException)
        {
            var path = PathFor(receiver);
            File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
            _cache.TryRemove(path, out _);
            return new();
        }
    }

    internal void Remove(BoxClient receiver)
    {
        var path = PathFor(receiver);
        _cache.TryRemove(path, out _);
        DeleteIfPresent(LegacyPath(receiver.Address));
        DeleteIfPresent(path);
    }

    static void DeleteIfPresent(string path)
    {
        try { File.Delete(path); }
        catch(DirectoryNotFoundException) { }
    }
}

static class LaunchAtSignIn
{
    internal const string Switch = "--sign-in";
    const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "ScreenBridge";

    internal static bool IsRegistered(string? expectedExecutable = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: false);
            if (key?.GetValue(ValueName) is not string value || string.IsNullOrWhiteSpace(value)) return false;
            if (string.IsNullOrWhiteSpace(expectedExecutable)) return true;
            return value.Contains(expectedExecutable, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static void Configure(bool enabled, string executable, string? managedEntry = null)
    {
        if (enabled && (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable)))
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey);
            if (enabled)
            {
                var entry = managedEntry is null ? "" : $" \"{managedEntry}\"";
                key.SetValue(ValueName, $"\"{executable}\"{entry} {Switch}");
            }
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}
