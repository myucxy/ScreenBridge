using Microsoft.Win32;
using System.Text.Json;

namespace ScreenBridge;

sealed record OutputSelection(string Connector, string? Edid)
{
    internal static OutputSelection From(DisplayInfo display) => new(display.Connector, display.EdidSha256);

    internal DisplayInfo? Resolve(IReadOnlyList<DisplayInfo> displays)
    {
        var exact=displays.FirstOrDefault(display=>display.Connector==Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(display.EdidSha256,Edid));
        if(exact is not null || string.IsNullOrEmpty(Edid))return exact;
        var matches=displays.Where(display=>!display.SharedEdid&&StringComparer.OrdinalIgnoreCase.Equals(display.EdidSha256,Edid)).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
}

sealed record ReceiverPreferences(OutputSelection[]? Selected = null, bool ResumeAtSignIn = false,
    bool ResumeRequested = false, bool FollowWindows = true, bool Experimental = false)
{
    internal DisplayInfo[] Eligible(BoxStatus status)
    {
        var connected=(status.Displays??[]).Where(display=>display.Modes is {Length:>0}).ToArray();
        if(Selected is null)return connected;
        var selected=Selected.Select(selection=>selection.Resolve(connected)).OfType<DisplayInfo>().ToHashSet();
        return connected.Where(selected.Contains).ToArray();
    }

    internal bool Resume => ResumeAtSignIn && ResumeRequested;
}

sealed class ReceiverPreferenceStore(string settings)
{
    string LegacyPath(System.Net.IPAddress address) => Path.Combine(settings, "receivers", address.ToString(), "preferences.json");
    string PathFor(BoxClient receiver) => Path.Combine(settings, "receiver-plans", receiver.Fingerprint + ".json");

    static ReceiverPreferences ReadFile(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<ReceiverPreferences>(File.ReadAllText(path)) ?? new() : new();

    internal ReceiverPreferences Read(BoxClient receiver) => ReadFile(PathFor(receiver));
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
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences));
            File.Move(temporary, path, overwrite:true);
        }
        finally { File.Delete(temporary); }
    }

    internal void Remove(BoxClient receiver)
    {
        DeleteIfPresent(LegacyPath(receiver.Address));
        DeleteIfPresent(PathFor(receiver));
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

    internal static void Configure(bool enabled, string executable)
    {
        if (enabled && (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable)))
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey);
            if (enabled) key.SetValue(ValueName, $"\"{executable}\" {Switch}");
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}
