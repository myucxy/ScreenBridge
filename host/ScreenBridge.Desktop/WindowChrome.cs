using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

static class WindowChrome
{
    internal const double TitleBarHeight = 36;
    internal const double CornerRadiusValue = 12;
    internal static readonly IBrush TitleBarBrush = Brush.Parse("#0D1B2F");
    internal static readonly IBrush TitleBarDividerBrush = Brush.Parse("#1F344F");
    internal static readonly IBrush WindowBorderBrush = Brush.Parse("#344E6B");

    internal static void BindCloseHover(Button button, Control icon, IBrush restBrush)
    {
        if (icon is not Viewbox { Child: Avalonia.Controls.Shapes.Path path }) return;
        button.PointerEntered += (_, _) => path.Stroke = Brushes.White;
        button.PointerExited += (_, _) => path.Stroke = restBrush;
    }

    internal static void ConfigureRoundedWindow(Window window)
    {
        window.SystemDecorations = SystemDecorations.None;
        window.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        window.Background = Brushes.Transparent;
    }

    internal static Grid CreateResizeOverlay(Window window, Func<bool> canResize)
    {
        var overlay = new Grid();
        const double edge = 5;
        const double corner = 8;

        void AddGrip(WindowEdge target, StandardCursorType cursor, HorizontalAlignment h, VerticalAlignment v, double width, double height, Thickness margin = default)
        {
            var grip = new Border
            {
                Background = Brushes.Transparent,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Margin = margin,
                Cursor = new Cursor(cursor)
            };
            if (!double.IsNaN(width)) grip.Width = width;
            if (!double.IsNaN(height)) grip.Height = height;
            grip.PointerPressed += (_, e) =>
            {
                if (!canResize() || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                window.BeginResizeDrag(target, e);
            };
            overlay.Children.Add(grip);
        }

        // Keep top edge thin (4 px) and start East grip below the titlebar so caption buttons stay fully clickable.
        AddGrip(WindowEdge.West, StandardCursorType.SizeWestEast, HorizontalAlignment.Left, VerticalAlignment.Stretch, edge, double.NaN);
        AddGrip(WindowEdge.East, StandardCursorType.SizeWestEast, HorizontalAlignment.Right, VerticalAlignment.Stretch, edge, double.NaN, new Thickness(0, TitleBarHeight, 0, 0));
        AddGrip(WindowEdge.North, StandardCursorType.SizeNorthSouth, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 4);
        AddGrip(WindowEdge.South, StandardCursorType.SizeNorthSouth, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, edge);
        AddGrip(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top, corner, corner);
        AddGrip(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top, corner, 4);
        AddGrip(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom, corner, corner);
        AddGrip(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom, corner, corner);

        overlay.IsVisible = canResize();
        return overlay;
    }
}

sealed class ChromeDialog : Window
{
    readonly ContentControl bodyHost = new();
    readonly Grid resizeOverlay;
    readonly TextBlock headerLabel;
    readonly bool customHeaderTitle;

    internal ChromeDialog(string title, double width, string? headerTitle, string closeTooltip, Control closeIcon, IBrush backgroundBrush, IBrush textBrush, IBrush mutedBrush, object? cancelResult = null)
    {
        Title = title;
        Width = width;
        MinWidth = Math.Min(width, 390);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        Foreground = textBrush;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        WindowChrome.ConfigureRoundedWindow(this);

        customHeaderTitle = !string.IsNullOrEmpty(headerTitle);
        headerLabel = new TextBlock
        {
            Text = customHeaderTitle ? headerTitle : title,
            FontSize = 12.5,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var drag = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(14, 0, 8, 0),
            Child = headerLabel
        };
        drag.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };

        var closeButton = new Button
        {
            Width = 42,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = closeIcon,
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        closeButton.Classes.Add("quiet");
        closeButton.Classes.Add("caption-close");
        WindowChrome.BindCloseHover(closeButton, closeIcon, mutedBrush);
        ToolTip.SetTip(closeButton, closeTooltip);
        AutomationProperties.SetName(closeButton, closeTooltip);
        closeButton.Click += (_, _) =>
        {
            if (cancelResult is not null) Close(cancelResult);
            else Close();
        };

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(drag, 0);
        Grid.SetColumn(closeButton, 1);
        headerRow.Children.Add(drag);
        headerRow.Children.Add(closeButton);

        var header = new Border
        {
            Height = WindowChrome.TitleBarHeight,
            Background = WindowChrome.TitleBarBrush,
            BorderBrush = WindowChrome.TitleBarDividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerRow
        };

        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(header, 0);
        Grid.SetRow(bodyHost, 1);
        frame.Children.Add(header);
        frame.Children.Add(bodyHost);

        resizeOverlay = WindowChrome.CreateResizeOverlay(this, () => CanResize && WindowState == WindowState.Normal);
        var host = new Grid();
        host.Children.Add(frame);
        host.Children.Add(resizeOverlay);

        Content = new Border
        {
            Background = backgroundBrush,
            BorderBrush = WindowChrome.WindowBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WindowChrome.CornerRadiusValue),
            ClipToBounds = true,
            Child = host
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == CanResizeProperty || e.Property == WindowStateProperty)
                resizeOverlay.IsVisible = CanResize && WindowState == WindowState.Normal;
            else if (e.Property == TitleProperty && !customHeaderTitle)
                headerLabel.Text = Title ?? "";
        };
    }

    internal void SetBody(Control body) => bodyHost.Content = body;
}
