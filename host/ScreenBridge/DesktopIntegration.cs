using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ScreenBridge;

static class DesktopIntegration
{
    internal const string ShortcutFileName = "屏桥 ScreenBridge.lnk";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    sealed record StartupPreference(bool LaunchAtSignIn);

    static string PrefPath(string settingsFolder) => Path.Combine(settingsFolder, "startup.json");

    internal static bool ReadStartupAlways(string settingsFolder)
    {
        var path = PrefPath(settingsFolder);
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<StartupPreference>(File.ReadAllText(path), Json);
                if (loaded is not null) return loaded.LaunchAtSignIn;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return false;
    }

    internal static void SaveStartupAlways(string settingsFolder, bool enabled)
    {
        Directory.CreateDirectory(settingsFolder);
        var path = PrefPath(settingsFolder);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(new StartupPreference(enabled), Json));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal static bool IsProductionFolder(string settingsFolder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(settingsFolder))
            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Program.DefaultDataFolder())), StringComparison.OrdinalIgnoreCase);

    internal static string DesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutFileName);

    internal static string StartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

    internal static string StartMenuGroupShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ScreenBridge", ShortcutFileName);

    static readonly object _shortcutCacheGate = new();
    static long _shortcutCacheGen = 1;
    static long _shortcutCacheTick;
    static bool _desktopShortcutCached;
    static bool _startMenuShortcutCached;
    const long ShortcutCacheTtlMs = 5_000;

    internal static void InvalidateShortcutCache()
    {
        Interlocked.Increment(ref _shortcutCacheGen);
        lock (_shortcutCacheGate) _shortcutCacheTick = 0;
    }

    static void EnsureShortcutCache()
    {
        var now = Environment.TickCount64;
        var gen = Volatile.Read(ref _shortcutCacheGen);
        lock (_shortcutCacheGate)
        {
            if (_shortcutCacheTick != 0 && now - _shortcutCacheTick < ShortcutCacheTtlMs)
                return;
        }
        var desktop = File.Exists(DesktopShortcutPath());
        var start = File.Exists(StartMenuShortcutPath()) || File.Exists(StartMenuGroupShortcutPath());
        lock (_shortcutCacheGate)
        {
            if (Volatile.Read(ref _shortcutCacheGen) != gen) return;
            _desktopShortcutCached = desktop;
            _startMenuShortcutCached = start;
            _shortcutCacheTick = now == 0 ? 1 : now;
        }
    }

    internal static bool HasDesktopShortcut() { EnsureShortcutCache(); return _desktopShortcutCached; }

    internal static bool HasStartMenuShortcut() { EnsureShortcutCache(); return _startMenuShortcutCached; }

    internal static void CreateShortcut(string shortcutPath, string targetExe, string? description = null, string? managedEntry = null)
    {
        if (string.IsNullOrWhiteSpace(targetExe) || !Path.IsPathFullyQualified(targetExe))
            throw new ArgumentException("A fully qualified target executable path is required.", nameof(targetExe));
        var dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            CreateShortcutCore(shortcutPath, targetExe, description, managedEntry);
            InvalidateShortcutCache();
            return;
        }
        ExceptionDispatchInfo? captured = null;
        var sta = new Thread(() =>
        {
            try { CreateShortcutCore(shortcutPath, targetExe, description, managedEntry); }
            catch (Exception error) { captured = ExceptionDispatchInfo.Capture(error); }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        captured?.Throw();
        InvalidateShortcutCache();
    }

    static void CreateShortcutCore(string shortcutPath, string targetExe, string? description, string? managedEntry)
    {
        var shellLink = (IShellLinkW)new ShellLinkCoClass();
        try
        {
            shellLink.SetPath(targetExe);
            shellLink.SetWorkingDirectory(Path.GetDirectoryName(managedEntry ?? targetExe) ?? "");
            shellLink.SetIconLocation(managedEntry is null ? targetExe : Path.ChangeExtension(managedEntry, ".exe"), 0);
            if (managedEntry is not null) shellLink.SetArguments($"\"{managedEntry}\"");
            if (!string.IsNullOrEmpty(description))
                shellLink.SetDescription(description);
            var file = (IPersistFile)shellLink;
            file.Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shellLink);
        }
    }

    internal static void RemoveShortcut(string shortcutPath)
    {
        try
        {
            if (File.Exists(shortcutPath)) File.Delete(shortcutPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        InvalidateShortcutCache();
    }

    internal static void RemoveAllStartMenuShortcuts()
    {
        RemoveShortcut(StartMenuShortcutPath());
        var groupPath = StartMenuGroupShortcutPath();
        RemoveShortcut(groupPath);
        try
        {
            var groupDir = Path.GetDirectoryName(groupPath);
            if (!string.IsNullOrEmpty(groupDir) && Directory.Exists(groupDir) && !Directory.EnumerateFileSystemEntries(groupDir).Any())
                Directory.Delete(groupDir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLinkCoClass { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
