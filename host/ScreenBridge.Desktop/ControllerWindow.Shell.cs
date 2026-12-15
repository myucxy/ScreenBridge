using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    static readonly IBrush TextBrush = Brush.Parse("#F0F6FF"), BlueBrush = Brush.Parse("#A9CEFF"),
        SelectedBrush = Brush.Parse("#17364A"), DangerBrush = Brush.Parse("#FFADAB");
    readonly TextBlock receiverCount = Small(""), settingsLabel=Label(14);
    readonly Button allDisplays = new(), addDevice=new(), connectReceiver=new();
    Action? resizeReceiverNavigation;
    bool compactNavigation;
    sealed record ReceiverNavView(Button Button, MenuItem? Disconnect, MenuItem? Settings, TextBlock Name, TextBlock Status);

    static TextBlock Label(double size, IBrush? brush=null, bool bold=false) => new()
    {
        FontSize=size, Foreground=brush??TextBrush, FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal,
        VerticalAlignment=VerticalAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis
    };
    static TextBlock Small(string text) { var label=Label(12,MutedBrush);label.Text=text;return label; }
    static Grid Pair(Control left, Control right,double gap=8)
    {
        var grid=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),ColumnSpacing=gap};
        Place(grid,left,0,0);Place(grid,right,1,0);return grid;
    }
    static StackPanel Line(params Control[] controls)
    {
        var panel=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,VerticalAlignment=VerticalAlignment.Center};
        foreach(var control in controls)panel.Children.Add(control);
        return panel;
    }
    static Button Stretch(Button button) { button.HorizontalAlignment=HorizontalAlignment.Stretch;button.HorizontalContentAlignment=HorizontalAlignment.Center;return button; }
    static Button Nav(Button button) { button.HorizontalAlignment=HorizontalAlignment.Stretch;button.HorizontalContentAlignment=HorizontalAlignment.Stretch;button.Classes.Add("quiet");return button; }
    static WrapPanel Buttons(params Control[] controls)
    {
        var panel=new WrapPanel { Orientation=Orientation.Horizontal };
        foreach(var control in controls){ control.Margin=new Thickness(0,0,5,3);panel.Children.Add(control); }
        return panel;
    }
    TextBlock Hint(string text) => new() {Text=text,Foreground=MutedBrush,TextWrapping=TextWrapping.Wrap};
    Button Action(string label,Func<Task> action){var button=new Button();Open(button,label,action);return button;}
    static void Open(Button button,string label,Func<Task> action)
    {
        button.Content=label;
        button.Click+=async (_,_)=>await action();
    }
    static void Primary(Button button)
    {
        button.Background=AccentBrush;button.Foreground=BackgroundBrush;button.FontWeight=FontWeight.SemiBold;
        button.Classes.Add("primary");button.MinHeight=37;button.HorizontalContentAlignment=HorizontalAlignment.Center;
    }
    static void Quiet(Button button)
    {
        button.Classes.Add("quiet");button.Foreground=BlueBrush;button.FontSize=13;
    }
    static Control Symbol(string kind, double size=19, IBrush? color=null)
    {
        var d=kind switch
        {
            "android"=>"M7 2 H17 Q19 2 19 4 V20 Q19 22 17 22 H7 Q5 22 5 20 V4 Q5 2 7 2 Z M10 19 H14 M10 5 H14",
            "layout"=>"M2 4 H12 V16 H2 Z M15 7 H22 V19 H15 Z M5 20 H10 M7.5 16 V20",
            "settings"=>"M3 6 H9 M13 6 H21 M3 12 H14 M18 12 H21 M3 18 H6 M10 18 H21 M9 4 H13 V8 H9 Z M14 10 H18 V14 H14 Z M6 16 H10 V20 H6 Z",
            "update"=>"M20 10 A8 8 0 1 0 19 16 M20 4 V10 H14 M12 7 V16 M8 12 L12 16 16 12",
            "stream"=>"M3 5 H21 V19 H3 Z M10 9 L15 12 10 15 Z",
            "close"=>"M4 4 L20 20 M20 4 L4 20", "min"=>"M3 12 H21", "max"=>"M4 4 H20 V20 H4 Z",
            "restore"=>"M3 7 H17 V21 H3 Z M7 7 V3 H21 V17 H17",
            _=>"M4 4 H20 Q22 4 22 6 V16 Q22 18 20 18 H4 Q2 18 2 16 V6 Q2 4 4 4 Z M12 18 V22 M7 22 H17"
        };
        return new Viewbox{Width=size,Height=size,Child=new Avalonia.Controls.Shapes.Path{Data=Geometry.Parse(d),Width=24,Height=24,
            Stroke=color??BlueBrush,StrokeThickness=1.7,StrokeJoin=PenLineJoin.Round,StrokeLineCap=PenLineCap.Round}};
    }
    static Grid BrandMark()
    {
        var mark=new Grid{Width=37,Height=35};
        foreach(var front in new[]{false,true})mark.Children.Add(new Border{Width=27,Height=21,CornerRadius=new CornerRadius(5),
            HorizontalAlignment=front?HorizontalAlignment.Right:HorizontalAlignment.Left,VerticalAlignment=front?VerticalAlignment.Bottom:VerticalAlignment.Top,
            BorderBrush=front?AccentBrush:BlueBrush,BorderThickness=new Thickness(2.3),Background=front?SelectedBrush:BackgroundBrush});
        return mark;
    }

    bool pseudoMaximized;
    PixelPoint savedNormalPosition;
    Size savedNormalSize;

    Control WindowFrame(Control content)
    {
        WindowChrome.ConfigureRoundedWindow(this);
        var root=new Grid{RowDefinitions=new RowDefinitions($"{WindowChrome.TitleBarHeight},Auto,*")};
        var drag=new Border{Background=Brushes.Transparent,Padding=new Thickness(14,0,8,0),Child=Small(Title??"ScreenBridge")};
        Button zoom=null!;
        Border shell=null!;
        Grid resizeOverlay=null!;
        Point? maximizedPressPoint=null;
        PointerPressedEventArgs? maximizedPressArgs=null;
        double maximizedPressRatio=0.5;

        void UpdateFrameState()
        {
            var full=pseudoMaximized||WindowState==WindowState.Maximized;
            shell.CornerRadius=new CornerRadius(full?0:WindowChrome.CornerRadiusValue);
            shell.BorderThickness=new Thickness(full?0:1);
            resizeOverlay.IsVisible=!full&&CanResize;
            zoom.Content=Symbol(full?"restore":"max",14,MutedBrush);
            var name=full?T("还原","Restore"):T("最大化","Maximize");ToolTip.SetTip(zoom,name);AutomationProperties.SetName(zoom,name);
        }

        void RestoreFromPseudoMaximized(PixelPoint? anchorScreenPoint=null,double horizontalRatio=0.5)
        {
            if(!pseudoMaximized)return;
            pseudoMaximized=false;
            var targetWidth=savedNormalSize.Width>=MinWidth?savedNormalSize.Width:Math.Max(MinWidth,1120);
            var targetHeight=savedNormalSize.Height>=MinHeight?savedNormalSize.Height:Math.Max(MinHeight,720);
            Width=targetWidth;
            Height=targetHeight;
            if(anchorScreenPoint is { } cursor)
            {
                var scale=RenderScaling>0?RenderScaling:1d;
                var x=(int)Math.Round(cursor.X-targetWidth*scale*horizontalRatio);
                var y=(int)Math.Round(cursor.Y-WindowChrome.TitleBarHeight*scale*0.5);
                Position=new PixelPoint(x,y);
            }
            else
            {
                Position=savedNormalPosition;
            }
            ClampToWorkingArea();
            UpdateFrameState();
        }

        void ToggleMaximize()
        {
            maximizedPressPoint=null;
            maximizedPressArgs=null;
            if(WindowState==WindowState.Maximized)
            {
                WindowState=WindowState.Normal;
                pseudoMaximized=false;
                UpdateFrameState();
                return;
            }
            if(pseudoMaximized)
            {
                RestoreFromPseudoMaximized();
                return;
            }
            var screen=Screens.ScreenFromWindow(this);
            if(screen is null||screen.Scaling<=0)
            {
                WindowState=WindowState.Maximized;
                return;
            }
            savedNormalPosition=Position;
            var rendered=ClientSize.Width>0&&ClientSize.Height>0?ClientSize:Bounds.Size;
            savedNormalSize=new Size(
                rendered.Width>0?rendered.Width:(double.IsFinite(Width)?Width:1120),
                rendered.Height>0?rendered.Height:(double.IsFinite(Height)?Height:720));
            pseudoMaximized=true;
            Position=screen.WorkingArea.Position;
            Width=Math.Max(MinWidth,screen.WorkingArea.Width/screen.Scaling);
            Height=Math.Max(MinHeight,screen.WorkingArea.Height/screen.Scaling);
            UpdateFrameState();
        }

        drag.PointerPressed+=(_,e)=>{
            if(!e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed)return;
            if(e.ClickCount==2){ ToggleMaximize(); return; }
            if(pseudoMaximized)
            {
                var pt=e.GetPosition(drag);
                maximizedPressPoint=pt;
                maximizedPressArgs=e;
                maximizedPressRatio=drag.Bounds.Width>1?Math.Clamp(pt.X/drag.Bounds.Width,0.1,0.9):0.5;
                return;
            }
            BeginMoveDrag(e);
        };
        drag.PointerMoved+=(_,e)=>{
            if(maximizedPressPoint is not { } start || maximizedPressArgs is not { } pressArgs)return;
            if(!e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed){ maximizedPressPoint=null; maximizedPressArgs=null; return; }
            var current=e.GetPosition(drag);
            if(Math.Abs(current.X-start.X)<5&&Math.Abs(current.Y-start.Y)<5)return;
            maximizedPressPoint=null;
            maximizedPressArgs=null;
            var cursor=this.PointToScreen(e.GetPosition(this));
            RestoreFromPseudoMaximized(cursor,maximizedPressRatio);
            BeginMoveDrag(pressArgs);
        };
        drag.PointerReleased+=(_,_)=>{ maximizedPressPoint=null; maximizedPressArgs=null; };
        drag.PointerCaptureLost+=(_,_)=>{ maximizedPressPoint=null; maximizedPressArgs=null; };
        Button Caption(string key,string name,Action handler,bool isClose=false)
        {
            var icon=Symbol(key,14,MutedBrush);
            var button=new Button{Width=42,VerticalAlignment=VerticalAlignment.Stretch,Content=icon,CornerRadius=new CornerRadius(0),
                Padding=new Thickness(0),HorizontalContentAlignment=HorizontalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center};
            button.Classes.Add("quiet");
            if(isClose){ button.Classes.Add("caption-close"); WindowChrome.BindCloseHover(button,icon,MutedBrush); }
            button.Click+=(_,_)=>handler();ToolTip.SetTip(button,name);AutomationProperties.SetName(button,name);return button;
        }
        zoom=Caption("max",T("最大化","Maximize"),ToggleMaximize);
        var closeTip=OperatingSystem.IsWindows() && !LayoutLab && !DashboardLab ? T("关闭到托盘","Hide to tray") : T("关闭","Close");
        var controls=Line(Caption("min",T("最小化","Minimize"),()=>WindowState=WindowState.Minimized),zoom,
            Caption("close",closeTip,Close,isClose:true));
        controls.Spacing=0;
        controls.VerticalAlignment=VerticalAlignment.Stretch;
        var titleBar=new Border
        {
            Background=WindowChrome.TitleBarBrush,
            BorderBrush=WindowChrome.TitleBarDividerBrush,
            BorderThickness=new Thickness(0,0,0,1),
            Child=Pair(drag,controls,0)
        };
        Place(root,titleBar,0,0);
        Place(root,new ScrollViewer{Content=changeBar,MaxHeight=144,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},0,1);
        Place(root,content,0,2);
        resizeOverlay=WindowChrome.CreateResizeOverlay(this,()=>CanResize&&!pseudoMaximized&&WindowState==WindowState.Normal);
        var host=new Grid();
        host.Children.Add(root);
        host.Children.Add(resizeOverlay);
        shell=new Border{BorderBrush=WindowChrome.WindowBorderBrush,BorderThickness=new Thickness(1),Child=host,Background=BackgroundBrush,
            CornerRadius=new CornerRadius(WindowChrome.CornerRadiusValue),ClipToBounds=true};
        PropertyChanged+=(_,e)=>{
            if(e.Property==WindowStateProperty||e.Property==CanResizeProperty) UpdateFrameState();
        };
        UpdateFrameState();
        return shell;
    }

    Control BuildDashboard()
    {
        var root=new Grid{ColumnDefinitions=new ColumnDefinitions("192,*")};
        var sidebar=new Grid{RowDefinitions=new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"),RowSpacing=5,Margin=new Thickness(11,13,11,14)};
        var title=Label(chinese?22:16,TextBrush,true);title.Text=T("屏桥","ScreenBridge");
        var brand=Line(BrandMark(),new StackPanel{Children={title,Small(T("ScreenBridge","LAN displays"))}});brand.Margin=new Thickness(8,0,0,17);
        Place(sidebar,brand,0,0);
        Open(allDisplays,"",()=>NavigateAsync(null));
        allDisplays.Content=Line(Symbol("desktop"),new TextBlock{Text=T("全部显示器","All displays")});
        Open(openLayout,"",()=>RunOperation(OpenDisplayLayoutAsync));
        openLayout.Content=Line(Symbol("layout"),new TextBlock{Text=T("显示布局","Display layout")});
        Place(sidebar,Nav(allDisplays),0,1);Place(sidebar,Nav(openLayout),0,2);
        var sidebarAdd=Action("＋",()=>ShowAddReceiverAsync());
        Quiet(sidebarAdd);sidebarAdd.Padding=new Thickness(6,1);sidebarAdd.MinHeight=24;sidebarAdd.FontSize=14;
        ToolTip.SetTip(sidebarAdd,T("添加接收端","Add receiver"));
        AutomationProperties.SetName(sidebarAdd,T("添加接收端","Add receiver"));
        var receiverHeader=Pair(receiverCount,sidebarAdd,4);receiverHeader.Margin=new Thickness(9,16,4,5);
        Place(sidebar,receiverHeader,0,3);
        Place(sidebar,new ScrollViewer{Content=receiverRows,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},0,4);
        Open(openSettings,"",ShowSettingsAsync);openSettings.Content=Line(Symbol("settings"),settingsLabel);settingsLabel.MaxWidth=117;
        Place(sidebar,Nav(openSettings),0,5);
        Place(root,new Border{Background=Brush.Parse("#0D1B2F"),Child=sidebar,BorderThickness=new Thickness(0,0,1,0),BorderBrush=OutlineBrush},0,0);
        Place(root,workspace,1,0);
        AutomationProperties.SetName(allDisplays,T("全部显示器","All displays"));
        AutomationProperties.SetName(openLayout,T("显示布局","Display layout"));
        AutomationProperties.SetName(openSettings,T("设置与偏好","Settings"));
        resizeReceiverNavigation=()=>{
            var onLayout=topologyPage is not null && workspace.Content==topologyPage;
            compactNavigation=(editingReceiver || managingReceiver || receiverFilter!=null || onLayout) && root.Bounds.Width>0 && root.Bounds.Width<(chinese?934:1010);
            var navWidth=compactNavigation?66:192;
            if(root.ColumnDefinitions[0].Width.Value!=navWidth)root.ColumnDefinitions[0].Width=new GridLength(navWidth);
            sidebar.Margin=compactNavigation?new Thickness(6,12):new Thickness(11,13,11,14);
            brand.Children[1].IsVisible=receiverCount.IsVisible=!compactNavigation;
            receiverHeader.Margin=compactNavigation?new Thickness(0,8,4,3):new Thickness(9,16,4,5);
            foreach(var b in new[]{allDisplays,openLayout,openSettings})
            {
                if(b.Content is StackPanel line)line.Children[1].IsVisible=!compactNavigation;
                b.HorizontalContentAlignment=compactNavigation?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
                ToolTip.SetTip(b,compactNavigation?AutomationProperties.GetName(b):null);
            }
            foreach(var view in receiverNavigation.Values)SizeReceiverButton(view.Button);
        };
        root.SizeChanged+=(_,_)=>resizeReceiverNavigation();
        workspace.PropertyChanged+=(_,e)=>{if(e.Property==ContentControl.ContentProperty)resizeReceiverNavigation();};
        displayPage=BuildDashboardPage();
        settingsWorkspace=BuildReceiverWorkspace();
        settingsWorkspace.IsVisible=false;
        toolsWorkspace=BuildReceiverTools();
        toolsWorkspace.IsVisible=false;
        dashboardPage=new Grid{Children={displayPage,settingsWorkspace,toolsWorkspace}};
        workspace.Content=dashboardPage;
        RenderDashboard();
        return WindowFrame(root);
    }

    void SizeReceiverButton(Button button)
    {
        if(button.Content is not Grid grid)return;
        grid.Children[1].IsVisible=!compactNavigation;
        button.HorizontalContentAlignment=compactNavigation?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
    }

    void RenderReceiverNavigation()
    {
        var entries=devices.Where(entry=>entry.Paired||!OperatingSystem.IsWindows()).ToArray();
        receiverCount.Text=T($"已添加接收端　{entries.Length}",$"Receivers    {entries.Length}");
        var keys=entries.Select(entry=>$"{entry.Id}|{entry.Address}|{entry.Platform}|{entry.Paired}").ToArray();
        if(!keys.SequenceEqual(receiverNavigationKeys))
        {
            receiverNavigationKeys=keys;receiverRows.Children.Clear();receiverNavigation.Clear();
            foreach(var entry in entries)AddReceiverNavigation(entry);
        }
        var inLayout=topologyPage!=null&&workspace.Content==topologyPage;
        allDisplays.Background=!inLayout && !editingReceiver && receiverFilter is null?SelectedBrush:Brushes.Transparent;
        openLayout.Background=inLayout?SelectedBrush:Brushes.Transparent;
        foreach(var entry in entries)
        {
            var view=receiverNavigation[entry.Id];var receiver=inventory.GetValueOrDefault(entry.Id);
            view.Name.Text=DisplayName(entry);
            var live=receiver is null?0:ConfirmedCount(receiver);
            var failed=receiver?.Outputs.Count(output=>output.Retryable)??0;
            view.Status.Text=!entry.Paired?T("待配对","Unpaired"):receiver is null?T("读取中…","Reading…"):
                !receiver.Online?T("离线或需检查","Check device"):receiver.Sleeping?T("跟随系统待机","Standby"):receiver.Tools?.Standby==true?T("屏幕待机","Display asleep"):
                failed>0?T($"{failed} 路需处理",$"{failed} need attention"):live>0?T($"已连接 {live} 路",$"{live} connected"):
                receiver.Outputs.Any(o=>o.Local && !o.Occupied && o.State=="rendering_unverified")?T("待确认画面","Awaiting picture"):
                receiver.Outputs.Any(o=>o.Local && !o.Occupied && o.State is "starting" or "video_pairing")?T("正在连接","Connecting"):
                receiver.Outputs.Any(o=>o.Occupied)?T("其他电脑使用中","In use by another PC"):T("在线 · 未连接","Online · Idle");
            view.Status.Foreground=failed>0?WarningBrush:live>0&&receiver?.Sleeping!=true?AccentBrush:MutedBrush;
            var label=$"{view.Name.Text} · {entry.Address} · {view.Status.Text}";
            AutomationProperties.SetName(view.Button,label);ToolTip.SetTip(view.Button,label);
            view.Button.Background=!inLayout&&(editingReceiver?selected?.Id==entry.Id:receiverFilter==entry.Address)?SelectedBrush:Brushes.Transparent;
            if(view.Disconnect is {} disconnect)disconnect.IsEnabled=receiver?.Requested==true;
            if(view.Settings is {} settings)settings.IsEnabled=receiver is not null;
        }
    }
}
