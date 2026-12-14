using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    TrayIcon? desktopTray;
    NativeMenuItem? trayDisconnectAll;
    bool exitRequested;

    static bool ChooseChinese(string[] args)
    {
        if (args.Contains("--zh")) return true;
        if (args.Contains("--en")) return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var profile = args.Contains("--test-profile") ? Path.Combine("ScreenBridge.Desktop", "TestHost") : "ScreenBridge";
                var choice = File.ReadAllText(Path.Combine(home, profile, "language.txt")).Trim();
                if (choice is "zh-CN" or "en") return choice == "zh-CN";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    void ConfigureDesktopLifetime()
    {
        using var icon = AssetLoader.Open(new Uri("avares://ScreenBridge.Desktop/ScreenBridge.ico"));
        Icon = new WindowIcon(icon);
        if (!OperatingSystem.IsWindows()) return;
        var menu = new NativeMenu();
        menu.Items.Add(MenuAction(T("打开", "Open"), () => { ShowDesktopWindow(); return Task.CompletedTask; }));
        menu.Items.Add(MenuAction(T("连接默认方案", "Connect default plan"), () => RunConnectionAsync(() => SendDashboardAsync("connect-default"))));
        trayDisconnectAll = MenuAction(T("断开本机全部", "Disconnect all local streams"), async () => { ShowDesktopWindow(); await DisconnectAllConfirmedAsync(); });
        menu.Items.Add(trayDisconnectAll);
        menu.Items.Add(MenuAction(T("退出", "Exit"), ConfirmDesktopExitAsync));
        desktopTray = new TrayIcon { Icon = Icon, ToolTipText = Title, Menu = menu, IsVisible = true };
        desktopTray.Clicked += (_, _) => ShowDesktopWindow();
        Closed += (_, _) => desktopTray?.Dispose();
        if (arguments.Contains("--sign-in"))
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            EventHandler? hideOnce = null;
            hideOnce = (_, _) => { Opened -= hideOnce; Hide(); };
            Opened += hideOnce;
        }
    }

    static NativeMenuItem MenuAction(string title, Func<Task> action)
    {
        var item = new NativeMenuItem(title);
        item.Click += async (_, _) => await action();
        return item;
    }

    internal void ShowDesktopWindow()
    {
        if (exitRequested) return;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    internal void RequestExternalExit() => RequestDesktopExit();

    async Task ConfirmDesktopExitAsync()
    {
        var active = inventory.Values.Sum(ConfirmedCount);
        if (dashboard?.Active == true || active > 0 || trialDecision is not null)
        {
            ShowDesktopWindow();
            var prompt = active > 0
                ? T($"当前仍有 {active} 路屏幕正在连接，退出将断开这些显示。确定退出？", $"{active} display(s) are connected. Exiting will disconnect them. Exit anyway?")
                : T("当前有正在进行的连接或方向试用，退出将中止并释放连接。确定退出？", "A connection or orientation trial is active. Exiting will stop and release it. Exit anyway?");
            if (!await ConfirmAsync(T("退出屏桥", "Exit ScreenBridge"), prompt)) return;
        }
        RequestDesktopExit();
    }

    void RequestDesktopExit()
    {
        exitRequested = true;
        settingsDialog?.Close();
        Close();
    }

    async Task ChangeDesktopLanguageAsync(string language)
    {
        if (desktopSettings?.Language == language || windowsSession is null || operation is not null) return;
        await RunOperation(() => SettingsAsync("settings-language", name: language));
        if (desktopSettings?.Language != language || windowsSession is not { } session ||
            Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime) return;
        var nextArgs = arguments.Where(arg => arg is not ("--sign-in" or "--zh" or "--en"))
            .Append(language == "zh-CN" ? "--zh" : "--en").ToArray();
        var next = new ControllerWindow(nextArgs)
        {
            windowsSession = session, receiverFilter = receiverFilter, displayFilter = displayFilter,
            Width = Width, Height = Height, Position = Position, WindowStartupLocation = WindowStartupLocation.Manual
        };
        CacheEditor();
        await FlushPendingDraftsAsync();
        foreach (var (key, draft) in activeDrafts) next.activeDrafts[key] = draft;
        foreach(var (key,edit) in receiverEdits)next.receiverEdits[key]=edit;
        foreach (var id in acceptedChanges) next.acceptedChanges.Add(id);
        foreach (var id in handledChanges) next.handledChanges.Add(id);
        statusTimer.Stop();
        windowsSession = null;
        lifetime.MainWindow = next;
        next.Show();
        next.statusTimer.Start();
        await next.RunOperation(() => next.SendDashboardAsync("list"));
        if(editingReceiver && next.devices.FirstOrDefault(item=>item.Id==selected?.Id) is {} entry)
            await next.OpenReceiverSettingsAsync(entry,activeDisplay);
        else if(managingReceiver && next.devices.FirstOrDefault(item=>item.Id==toolsDevice) is {} managed)
            await next.OpenReceiverToolsAsync(managed);
        RequestDesktopExit();
    }
}
