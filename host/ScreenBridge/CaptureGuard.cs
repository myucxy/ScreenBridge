namespace ScreenBridge;

static class CaptureGuard
{
    static readonly string DefaultConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Sunshine","config","sunshine.conf");

    // With a single active display and the default Sunshine target, the only desktop available is the primary desktop.
    public static void VerifyMirror(string config)
    {
        var screens=Screen.AllScreens;
        if(screens.Length!=1||!screens[0].Primary)
            throw new InvalidOperationException(UiLanguage.Text("当前复制模式要求 Windows 只有一块活动显示器。", "This mirror mode requires a single active Windows display."));
        if(ReadSettings(config).TryGetValue("output_name",out var output)&&!string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException(UiLanguage.Text("Sunshine 已指定其他采集目标。请先将采集目标恢复为默认，再复制主屏。", "Sunshine has a fixed capture target. Restore its default target before mirroring the primary display."));
    }

    public static void VerifyMirror()=>VerifyMirror(DefaultConfig);

    static Dictionary<string,string> ReadSettings(string config)=>File.ReadLines(config)
        .Where(line=>!line.TrimStart().StartsWith('#'))
        .Select(line=>line.Split('=',2)).Where(parts=>parts.Length==2&&parts[0].Trim().Length>0)
        .GroupBy(parts=>parts[0].Trim(),StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group=>group.Key,group=>group.Last()[1].Trim(),StringComparer.OrdinalIgnoreCase);

}
