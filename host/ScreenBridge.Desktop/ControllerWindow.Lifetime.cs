using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    TrayIcon? desktopTray;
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
        menu.Items.Add(MenuAction(T("连接默认方案", "Connect default plan"), () => RunOperation(() => SendDashboardAsync("connect-default"))));
        menu.Items.Add(MenuAction(T("断开本机全部", "Disconnect all local streams"), async () => { ShowDesktopWindow(); await DisconnectAllConfirmedAsync(); }));
        menu.Items.Add(MenuAction(T("退出", "Exit"), () => { RequestDesktopExit(); return Task.CompletedTask; }));
        desktopTray = new TrayIcon { Icon = Icon, ToolTipText = Title, Menu = menu, IsVisible = true };
        desktopTray.Clicked += (_, _) => ShowDesktopWindow();
        Closed += (_, _) => desktopTray?.Dispose();
        if (arguments.Contains("--sign-in"))
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            Opened += (_, _) => Hide();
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
        foreach (var (key, draft) in activeDrafts) next.activeDrafts[key] = draft;
        foreach(var (key,edit) in receiverEdits)next.receiverEdits[key]=edit;
        statusTimer.Stop();
        windowsSession = null;
        lifetime.MainWindow = next;
        next.Show();
        next.statusTimer.Start();
        await next.RunOperation(() => next.SendDashboardAsync("list"));
        if(editingReceiver && next.devices.FirstOrDefault(item=>item.Id==selected?.Id) is {} entry)
            await next.OpenReceiverSettingsAsync(entry,activeDisplay);
        RequestDesktopExit();
    }
}
