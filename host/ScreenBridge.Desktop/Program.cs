using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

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
        var installRoot = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/').ToLowerInvariant();
        var exitEventName = @"Local\ScreenBridge-Desktop-Exit-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(installRoot))).ToLowerInvariant();
        using var shutdown = new EventWaitHandle(false, EventResetMode.AutoReset, exitEventName);
        var registration = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: ControllerWindow window })
                window.ShowDesktopWindow();
        }), null, Timeout.Infinite, executeOnlyOnce: false);
        var exitRegistration = ThreadPool.RegisterWaitForSingleObject(shutdown, (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: ControllerWindow window })
                window.RequestExternalExit();
        }), null, Timeout.Infinite, executeOnlyOnce: false);
        try { builder.StartWithClassicDesktopLifetime(args); }
        finally
        {
            exitRegistration.Unregister(null);
            registration.Unregister(null);
        }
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
        StyleSelectors();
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
            Styles.Add(new Style(s=>s.OfType<Button>().Class("caption-close").Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            {Setters={new Setter(ContentPresenter.BackgroundProperty,Brush.Parse(state==":pressed"?"#A52F3B":"#C43E4B"))}});
            Styles.Add(new Style(s=>s.OfType<Button>().Class("primary").Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            {Setters={new Setter(ContentPresenter.BackgroundProperty,Brush.Parse(state==":pressed"?"#50C6B1":"#9CF2E1")),
                new Setter(ContentPresenter.ForegroundProperty,Brush.Parse("#0A1425"))}});
        }
    }

    void StyleSelectors()
    {
        // Fluent's popup lives in a separate visual tree. Share the resources used by
        // its templates so pointer, keyboard and disabled states resolve in both trees.
        var dark = new ResourceDictionary();
        Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
        void ColorKeys(string hex, params string[] keys)
        {
            var brush = Brush.Parse(hex);
            foreach (var key in keys) dark[key] = brush;
        }
        ColorKeys("#192E47", "ComboBoxBackground", "ComboBoxItemBackgroundSelectedDisabled");
        ColorKeys("#112239", "ComboBoxDropDownBackground", "MenuFlyoutPresenterBackground", "ComboBoxBackgroundDisabled");
        ColorKeys("#607D98", "ComboBoxBorderBrush", "ComboBoxDropDownBorderBrush", "MenuFlyoutPresenterBorderBrush");
        ColorKeys("#293D56", "ComboBoxBorderBrushDisabled");
        ColorKeys("#203D56", "ComboBoxBackgroundPointerOver", "ComboBoxItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPointerOver");
        ColorKeys("#2A5063", "ComboBoxBackgroundPressed", "ComboBoxItemBackgroundPressed", "ComboBoxItemBackgroundSelectedPointerOver", "MenuFlyoutItemBackgroundPressed");
        ColorKeys("#173F4B", "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPressed");
        ColorKeys("#ACC0D5", "ComboBoxPlaceHolderForeground", "ComboBoxDropDownGlyphForeground", "ComboBoxBorderBrushPointerOver");
        ColorKeys("#76EAD4", "ComboBoxBackgroundBorderBrushFocused", "ComboBoxBorderBrushPressed", "ComboBoxDropDownGlyphForegroundFocused",
            "ComboBoxItemForegroundSelected", "ComboBoxItemBorderBrushSelected");
        ColorKeys("#F0F6FF", "ComboBoxForeground", "ComboBoxForegroundFocused", "ComboBoxForegroundFocusedPressed", "ComboBoxItemForeground",
            "ComboBoxItemForegroundPointerOver", "ComboBoxItemForegroundPressed", "ComboBoxItemForegroundSelectedPointerOver", "ComboBoxItemForegroundSelectedPressed");
        ColorKeys("#899EB3", "ComboBoxForegroundDisabled", "ComboBoxDropDownGlyphForegroundDisabled", "ComboBoxItemForegroundDisabled",
            "ComboBoxItemForegroundSelectedDisabled", "MenuFlyoutItemForegroundDisabled");

        var selectedText = new FuncDataTemplate<object>((value, _) =>
        {
            var label = new TextBlock { Text = value?.ToString(), TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(label, label.Text);
            return label;
        });
        Styles.Add(new Style(s => s.OfType<ComboBox>()) { Setters = {
            new Setter(ComboBox.MinHeightProperty, 32d), new Setter(ComboBox.PaddingProperty, new Thickness(9, 4, 0, 4)),
            new Setter(ComboBox.CornerRadiusProperty, new CornerRadius(8)), new Setter(ComboBox.FontSizeProperty, 13d),
            new Setter(ComboBox.VerticalAlignmentProperty, VerticalAlignment.Center), new Setter(ComboBox.MaxDropDownHeightProperty, 288d),
            new Setter(ComboBox.SelectionBoxItemTemplateProperty, selectedText),
            new Setter(ComboBox.ItemTemplateProperty, new FuncDataTemplate<object>((value, _) => new TextBlock {
                Text = value?.ToString(), MaxWidth = 400, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left }))
        } });
        Styles.Add(new Style(s => s.OfType<ComboBoxItem>()) { Setters = {
            new Setter(ComboBoxItem.MinHeightProperty, 32d), new Setter(ComboBoxItem.PaddingProperty, new Thickness(9, 5)),
            new Setter(ComboBoxItem.CornerRadiusProperty, new CornerRadius(5)), new Setter(ComboBoxItem.VerticalContentAlignmentProperty, VerticalAlignment.Center)
        } });
        Styles.Add(new Style(s => s.OfType<ComboBox>().Class(":dropdownopen").Template().OfType<Border>().Name("Background")) {
            Setters = { new Setter(Border.BorderBrushProperty, dark["ComboBoxBackgroundBorderBrushFocused"]) }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ControllerWindow(desktop.Args ?? []);
        base.OnFrameworkInitializationCompleted();
    }
}
