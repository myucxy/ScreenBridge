using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Diagnostics;

namespace ScreenBridge.Desktop;

static class Program
{
    internal static long Started { get; private set; }
    [STAThread]
    public static void Main(string[] args)
    {
        Started = Stopwatch.GetTimestamp();
        var builder = AppBuilder.Configure<DesktopApp>().UsePlatformDetect();
        if (!OperatingSystem.IsWindows() || args.Any(arg => arg is "--smoke" or "--measure" or "--dashboard-smoke"))
        {
            builder.StartWithClassicDesktopLifetime(args);
            return;
        }
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ScreenBridge-Desktop-Activate");
        using var instance = new Mutex(true, @"Local\ScreenBridge-Avalonia", out var first);
        if (!first) { activation.Set(); return; }
        var registration = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: ControllerWindow window })
                window.ShowDesktopWindow();
        }), null, Timeout.Infinite, executeOnlyOnce: false);
        try { builder.StartWithClassicDesktopLifetime(args); }
        finally { registration.Unregister(null); }
    }
}

sealed class DesktopApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        Resources["ControlCornerRadius"]=new CornerRadius(5);
        Resources["SystemAccentColor"]=Color.Parse("#76EAD4");
        Styles.Add(new Style(s=>s.OfType<Button>()) { Setters={
            new Setter(Button.CornerRadiusProperty,new CornerRadius(8)),new Setter(Button.PaddingProperty,new Thickness(10,6)),
            new Setter(Button.BackgroundProperty,Brush.Parse("#192E47")),new Setter(Button.ForegroundProperty,Brush.Parse("#F0F6FF")),
            new Setter(Button.BorderBrushProperty,Brush.Parse("#314961")) } });
        Styles.Add(new Style(s=>s.OfType<Button>().Class("quiet")) {Setters={
            new Setter(Button.BackgroundProperty,Brushes.Transparent),new Setter(Button.BorderBrushProperty,Brushes.Transparent) }});
        Styles.Add(new Style(s=>s.OfType<Button>().Class("quiet").Class(":disabled").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {Setters={new Setter(ContentPresenter.BackgroundProperty,Brushes.Transparent),new Setter(ContentPresenter.BorderBrushProperty,Brushes.Transparent)}});
        foreach(var state in new[]{":pointerover",":pressed"})
        {
            Styles.Add(new Style(s=>s.OfType<Button>().Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            {Setters={new Setter(ContentPresenter.BackgroundProperty,Brush.Parse(state==":pressed"?"#264663":"#203D56"))}});
            Styles.Add(new Style(s=>s.OfType<Button>().Class("primary").Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            {Setters={new Setter(ContentPresenter.BackgroundProperty,Brush.Parse(state==":pressed"?"#50C6B1":"#9CF2E1")),
                new Setter(ContentPresenter.ForegroundProperty,Brush.Parse("#0A1425"))}});
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ControllerWindow(desktop.Args ?? []);
        base.OnFrameworkInitializationCompleted();
    }
}
