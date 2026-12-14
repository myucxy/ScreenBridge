using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    readonly TextBlock deviceTitle=Label(22,TextBrush,true),deviceMeta=Small(""),deviceOnline=Label(12,AccentBrush);
    readonly TextBox receiverName=new(){MaxLength=40};
    readonly ComboBox standby=new(),orientation=new();
    static readonly int[] IdleIntervals=[60,120,300,600,0];
    readonly Button saveDevice=new(),tryDirection=new(),resetPreview=new(),undoGrid=new(),clearHighlight=new(),clearStaleLayout=new();
    readonly RadioButton privateScope = new(), sharedScope = new();
    readonly Button scopeHelp = new();
    readonly Button[] shapeButtons=[new(),new(),new(),new(),new()];
    static readonly int[] ShapePresets=[0,1,4,6,7];
    readonly WrapPanel ports=new();
    readonly TextBlock zoneUsage=Small(""),previewTitle=Label(13,TextBrush,true),previewHelp=Small("");
    readonly TextBlock editorResult=new(){FontSize=12,Foreground=AccentBrush,TextWrapping=TextWrapping.Wrap};
    readonly TextBlock rotationHint=new(){FontSize=12,Foreground=WarningBrush,TextWrapping=TextWrapping.Wrap};
    readonly ScrollViewer editorScroll=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    readonly ContentControl deviceNotice=new(){IsVisible=false},turnNotice=new(){IsVisible=false},layoutNotice=new(){IsVisible=false};
    readonly Button reloadConfig=new(),rebaseConfig=new(),backToDisplays=new();
    Control displayTabs=null!,baseFields=null!,standbyField=null!,splitFields=null!,scopeSelector=null!,layoutBar=null!,
        portRow=null!,editorConflict=null!,editorHeader=null!,editorControls=null!,manualSize=null!;
    readonly TextBlock noScreen=new(){Foreground=MutedBrush,TextWrapping=TextWrapping.Wrap};

    static void SelectedButton(Button b,bool active)
    {
        b.Foreground=active?AccentBrush:MutedBrush;
        b.Background=active?SelectedBrush:Brushes.Transparent;
        b.BorderBrush=active?Brush.Parse("#438780"):OutlineBrush;
    }

    enum ReceiverTab { Displays, Settings, Tools }
    Control ReceiverTabs(ReceiverTab current)
    {
        var displays = current == ReceiverTab.Settings ? backToDisplays : new Button();
        var settings = current == ReceiverTab.Displays ? receiverOptions : new Button();
        var tools = new Button();
        if (current == ReceiverTab.Settings) Open(displays,T("显示器","Displays"),ReturnFromSettingsAsync);
        else if (current == ReceiverTab.Tools) Open(displays,T("显示器","Displays"),ReturnFromToolsAsync);
        else displays.Content=T("显示器","Displays");
        if (current == ReceiverTab.Tools) Open(settings,T("接收端设置","Receiver settings"),()=>selected is {} entry ? OpenReceiverSettingsAsync(entry) : Task.CompletedTask);
        else if(current == ReceiverTab.Settings) settings.Content=T("接收端设置","Receiver settings");
        if (current == ReceiverTab.Tools) tools.Content=T("连接与维护","Connection tools");
        else Open(tools,T("连接与维护","Connection tools"),()=>selected is {} entry ? OpenReceiverToolsAsync(entry) : Task.CompletedTask);
        var buttons=new[]{displays,settings,tools};
        foreach(var button in buttons)
        {
            button.FontSize=13;button.Padding=new Thickness(10,5);button.MinHeight=30;
            button.CornerRadius=new CornerRadius(7);
            SelectedButton(button,button==buttons[(int)current]);
        }
        buttons[(int)current].IsTabStop=false;
        var tabs=Line(buttons);tabs.Spacing=3;
        return new Border{Child=tabs,Background=CardBrush,Padding=new Thickness(3),CornerRadius=new CornerRadius(10),
            BorderBrush=OutlineBrush,BorderThickness=new Thickness(1),VerticalAlignment=VerticalAlignment.Center};
    }

    Control BuildReceiverWorkspace()
    {
        var root=new Grid{Margin=new Thickness(18,11,18,12),RowDefinitions=new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto"),RowSpacing=8};
        root.SizeChanged+=(_,e)=>root.RowSpacing=e.NewSize.Height<600?5:8;
        var title=Line(deviceTitle,deviceOnline);
        var heading=new StackPanel{Spacing=3,Children={title,deviceMeta}};
        editorHeader=ReceiverHeader(heading,ReceiverTabs(ReceiverTab.Settings));Place(root,editorHeader,0,0);
        heading.SizeChanged+=(_,e)=>deviceTitle.MaxWidth=Math.Max(110,e.NewSize.Width-105);
        standby.ItemsSource=new[]{T("1 分钟","1 minute"),T("2 分钟","2 minutes"),T("5 分钟","5 minutes"),T("10 分钟","10 minutes"),T("保持亮屏","Always on")};
        var info=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto,Auto"),ColumnSpacing=13};
        AutomationProperties.SetName(receiverName,T("设备名称","Receiver name"));
        AutomationProperties.SetName(standby,T("闲置熄屏","Standby timeout"));
        var nameField=new Grid{ColumnDefinitions=new ColumnDefinitions("Auto,*"),ColumnSpacing=9};
        deviceNameField=nameField;
        Place(nameField,Small(T("设备名称","Name")),0,0);Place(nameField,receiverName,1,0);
        standby.MinWidth=chinese?100:116;
        standbyField=Line(Small(T("闲置熄屏","Standby")),standby);
        Open(saveDevice,T("保存设备信息","Save device info"),()=>ReviewChange(ChangeKind.Device));
        Place(info,nameField,0,0);Place(info,standbyField,1,0);Place(info,saveDevice,2,0);
        var baseCard=Card(info);baseCard.Padding=new Thickness(11,8);baseFields=baseCard;
        Place(root,baseCard,0,1);Place(root,deviceNotice,0,2);
        receiverName.TextChanging+=(_,_)=>DeviceFieldChanged();standby.SelectionChanged+=(_,_)=>DeviceFieldChanged();
        receiverName.KeyDown+=async (_,e)=>{if(e.Key==Key.Enter && CanSubmit(ChangeKind.Device)){e.Handled=true;await ReviewChange(ChangeKind.Device);}};
        var target=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),ColumnSpacing=6,RowDefinitions=new RowDefinitions("Auto,Auto")};
        AutomationProperties.SetName(orientation,T("显示方向","Orientation"));
        orientation.MinWidth=chinese?122:154;
        orientation.SelectionChanged+=(_,_)=>{if(!loadingEditor && orientation.SelectedIndex>=0)PreviewAngle(orientation.SelectedIndex*90);};
        Open(tryDirection,T("试用 15 秒","Try for 15s"),()=>ReviewChange(ChangeKind.Direction));
        var orientationRow=Line(Small(T("显示方向","Orientation")),orientation,tryDirection);
        Place(target,ports,0,0);Place(target,orientationRow,1,0);
        void LayoutPortRow()
        {
            var w=target.Bounds.Width;
            if(w<=0)return;
            var wrap=w<(chinese?620:650) || tryDirection.IsVisible && w<785;
            Grid.SetColumn(orientationRow,wrap?0:1);Grid.SetRow(orientationRow,wrap?1:0);
            Grid.SetColumnSpan(ports,wrap?2:1);Grid.SetColumnSpan(orientationRow,wrap?2:1);target.RowSpacing=wrap?5:0;
        }
        target.SizeChanged+=(_,_)=>LayoutPortRow();
        tryDirection.PropertyChanged+=(_,e)=>{if(e.Property==IsVisibleProperty)LayoutPortRow();};
        portRow=target;Place(root,target,0,3);
        var notices=new StackPanel{Spacing=4,Children={turnNotice,rotationHint}};
        Open(reloadConfig,T("使用最新设置","Load latest"),()=>ReviewChange(ChangeKind.Reload));
        Open(rebaseConfig,T("基于最新核对","Review on latest"),()=>{RebaseEditor();return Task.CompletedTask;});
        Open(clearStaleLayout,T("清除旧布局","Clear stale layout"),()=>ReviewChange(ChangeKind.ClearStale));
        clearStaleLayout.IsVisible=false;
        sharedNotice.FontSize=12;
        editorConflict=Pair(sharedNotice,Line(clearStaleLayout,reloadConfig,rebaseConfig));
        notices.Children.Add(editorConflict);Place(root,notices,0,4);
        splitFields=BuildScreenFields();
        var content=new StackPanel{Spacing=8};
        if(!OperatingSystem.IsWindows())
        {
            manualSize=Buttons(Field(T("预览宽度","Preview width"),width),Field(T("预览高度","Preview height"),height));
            content.Children.Add(manualSize);
        }
        content.Children.Add(noScreen);content.Children.Add(splitFields);
        editorScroll.Content=content;Place(root,editorScroll,0,5);
        var bottom=new StackPanel{Spacing=7};
        scopeSelector=BuildRegionAccess();
        Open(resetPreview,T("还原修改","Reset edits"),()=>{DiscardScreenDraft();ResetScreenEdit();return Task.CompletedTask;});
        Open(loadSplitDraft,T("继续编辑","Continue editing"),()=>{LoadLocalSplitDraft();return Task.CompletedTask;});
        Open(undoGrid,T("撤销网格重置","Undo grid reset"),()=>{RestorePreviousGrid();return Task.CompletedTask;});
        foreach(var b in new[]{resetPreview,loadSplitDraft,undoGrid})Quiet(b);
        var tools=Buttons(undoGrid,loadSplitDraft,resetPreview);tools.HorizontalAlignment=HorizontalAlignment.Right;
        var options=new WrapPanel();
        scopeSelector.Margin=new Thickness(0,0,12,0);
        options.Children.Add(scopeSelector);options.Children.Add(tools);editorControls=options;
        bottom.Children.Add(options);bottom.Children.Add(Divider());bottom.Children.Add(editorResult);
        layoutStatus.FontSize=12;previewTitle.TextWrapping=TextWrapping.Wrap;
        var summary=new StackPanel{Spacing=2,VerticalAlignment=VerticalAlignment.Center,Children={previewTitle,layoutStatus}};
        Open(applySplitPlan,"",()=>ReviewChange(ChangeKind.Layout));Primary(applySplitPlan);
        layoutBar=Pair(summary,applySplitPlan,10);
        bottom.Children.Add(layoutBar);bottom.Children.Add(layoutNotice);Place(root,bottom,0,6);
        KeyDown+=(_,e)=>{
            if(!editingReceiver || e.Key!=Key.Escape)return;
            if(trialDecision!=null){trialDecision.TrySetResult(false);e.Handled=true;}
            else if(pendingChange!=null){CancelReview();e.Handled=true;}
        };
        Closing+=(_,e)=>{if(!e.Cancel)trialDecision?.TrySetResult(false);};
        return root;
    }

    Control BuildRegionAccess()
    {
        var label = T("分区使用范围", "Region access");
        var help = T("仅本机将这块物理屏的所有分区保留给本机。\n\n共享分区允许其他已配对电脑连接空闲分区，多台电脑可同时使用不同分区。\n\n点击「应用」提交。若显示「请求更改」，需由正在使用的电脑确认。",
            "This PC only reserves every region on this physical display for this PC.\n\nShared regions lets other paired PCs connect to free regions. Different PCs can use different regions at the same time.\n\nSelect Apply to submit. If you see Request change, the PCs using the display must approve.");
        TextBlock Explanation() => new() { Text = help, TextWrapping = TextWrapping.Wrap, MaxWidth = 310 };
        var helpName = T("分区使用范围说明", "Region access help");
        scopeHelp.Content="?"; scopeHelp.Width=scopeHelp.Height=26; scopeHelp.MinHeight=0;
        scopeHelp.CornerRadius=new CornerRadius(13);scopeHelp.Padding=new Thickness(0);
        scopeHelp.HorizontalContentAlignment=HorizontalAlignment.Center;scopeHelp.VerticalContentAlignment=VerticalAlignment.Center;
        AutomationProperties.SetName(scopeHelp,helpName);AutomationProperties.SetHelpText(scopeHelp,help);
        var tip=Explanation(); ToolTip.SetTip(scopeHelp,tip);
        var flyout=new Flyout { Placement=PlacementMode.Top, Content=Explanation() };
        flyout.Opening+=(_,_)=>{ToolTip.SetIsOpen(scopeHelp,false);ToolTip.SetTip(scopeHelp,null);};
        flyout.Closed+=(_,_)=>ToolTip.SetTip(scopeHelp,tip);
        scopeHelp.Flyout=flyout;

        privateScope.Content=T("仅本机","This PC only"); sharedScope.Content=T("共享分区","Shared regions");
        privateScope.GroupName=sharedScope.GroupName=Guid.NewGuid().ToString("N");
        foreach(var radio in new[]{privateScope,sharedScope})
        {
            radio.MinHeight=32; radio.VerticalContentAlignment=VerticalAlignment.Center;
            // UI Automation selects native radio buttons by setting IsChecked. A model
            // refresh already matches sharedLayout and must not cancel a pending review.
            radio.IsCheckedChanged+=(_,_)=>
            {
                if(radio.IsChecked==true && sharedLayout!=(radio==sharedScope))SetShare(radio==sharedScope);
            };
            radio.KeyDown+=(_,e)=>
            {
                if(e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))return;
                var next=radio==privateScope?sharedScope:privateScope;
                next.Focus(NavigationMethod.Directional);SetShare(next==sharedScope);e.Handled=true;
            };
        }
        var choices=Buttons(Line(Small(label),scopeHelp),privateScope,sharedScope);
        AutomationProperties.SetName(choices,label);
        return choices;
    }

    Control BuildScreenFields()
    {
        var fields=new Grid{ColumnDefinitions=new ColumnDefinitions("1.12*,*"),ColumnSpacing=12,RowSpacing=9};
        var left=new Grid{RowDefinitions=new RowDefinitions("Auto,*,Auto"),RowSpacing=9};
        resolution.FontSize=12;resolution.VerticalAlignment=VerticalAlignment.Center;
        Place(left,Pair(Section(T("分屏预览","Preview")),resolution),0,0);Place(left,canvas,0,1);
        merge.Content=T("合并","Merge");separate.Content=T("拆开","Split");
        Open(clearHighlight,T("取消选区","Clear"),()=>{highlighted.Clear();RefreshLayout();return Task.CompletedTask;});
        Quiet(clearHighlight);clearHighlight.IsVisible=false;
        foreach(var b in new[]{merge,separate,clearHighlight}){b.FontSize=12;b.Padding=new Thickness(8,4);b.MinHeight=28;}
        previewHelp.TextWrapping=TextWrapping.Wrap;
        Place(left,Pair(previewHelp,Line(clearHighlight,merge,separate)),0,2);
        var leftCard=Card(left);leftCard.MinHeight=295;Place(fields,leftCard,0,0);
        var right=new Grid{RowDefinitions=new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*"),RowSpacing=7};
        playbackRate.MinWidth=chinese?108:132;
        AutomationProperties.SetName(playbackRate,T("分区帧率上限","Region frame rate limit"));
        Place(right,Pair(Section(T("屏幕拆分","Display split")),playbackRate),0,0);
        var presets=new Grid{ColumnDefinitions=new ColumnDefinitions("*,*,*,*,*"),ColumnSpacing=5};
        string[] titles=[T("整屏","Full"),T("左右","L / R"),T("上下","Stacked"),T("九宫格","3 × 3"),T("自定义","Custom")];
        string[] cuts=["","M14 2V20","M2 11H26","M10 2V20 M18 2V20 M2 8H26 M2 14H26","M11 2V20 M11 12H26"];
        for(var i=0;i<shapeButtons.Length;i++)
        {
            var index=i;var b=shapeButtons[i];var caption=Label(12);caption.Text=titles[i];caption.HorizontalAlignment=HorizontalAlignment.Center;
            var drawing=new Avalonia.Controls.Shapes.Path{Width=28,Height=22,HorizontalAlignment=HorizontalAlignment.Center,
                Data=Geometry.Parse("M4 2H24Q26 2 26 4V18Q26 20 24 20H4Q2 20 2 18V4Q2 2 4 2Z "+cuts[i]),Stroke=BlueBrush,StrokeThickness=1.5};
            b.Content=new StackPanel{Spacing=2,Children={drawing,caption}};b.Padding=new Thickness(1,4);
            AutomationProperties.SetName(b,titles[i]);Stretch(b);Place(presets,b,i,0);
            b.Click+=(_,_)=>{var value=ShapePresets[index];if(preset.SelectedIndex==value)ApplyPreset();else preset.SelectedIndex=value;};
        }
        Place(right,presets,0,1);
        var axes=new Grid{ColumnDefinitions=new ColumnDefinitions("*,*"),ColumnSpacing=10};
        Control Axis(bool col)
        {
            var count=col?columnCount:rowCount;var ratio=col?columnRatio:rowRatio;var pixels=col?columnPixels:rowPixels;
            count.MinWidth=58;
            pixels.FontSize=11;pixels.MaxLines=2;pixels.TextTrimming=TextTrimming.CharacterEllipsis;
            AutomationProperties.SetName(count,col?T("列数","Columns"):T("行数","Rows"));
            AutomationProperties.SetName(ratio,col?T("列比例","Column ratio"):T("行比例","Row ratio"));
            var title=Small(col?T("列比例","Col ratio"):T("行比例","Row ratio"));
            ToolTip.SetTip(title,col?T("从左到右，例如 1:2","Left to right, e.g. 1:2"):T("从上到下，例如 1:1","Top to bottom, e.g. 1:1"));
            return new StackPanel{Spacing=4,Children={Pair(title,count,3),ratio,pixels}};
        }
        Place(axes,Axis(true),0,0);Place(axes,Axis(false),1,0);Place(right,axes,0,2);
        Place(right,Divider(),0,3);Place(right,Pair(Section(T("启用分区","Enable regions")),zoneUsage),0,4);
        regionList.Margin=new Thickness(0,0,12,0);
        var scroll=new ScrollViewer{Content=regionList,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,MinHeight=92};
        Open(uncheckRegions,T("清空勾选","Clear selection"),()=>{
            if(plan!=null && !Whole){plan=plan with{Slots=plan.Slots.Select(slot=>slot with{Selected=false}).ToArray()};RefreshLayout();}
            return Task.CompletedTask;
        });
        Quiet(uncheckRegions);uncheckRegions.Padding=new Thickness(4,2);uncheckRegions.MinHeight=24;
        var regionArea=new Grid{RowDefinitions=new RowDefinitions("*,Auto")};
        Place(regionArea,scroll,0,0);Place(regionArea,uncheckRegions,0,1);
        Place(right,regionArea,0,5);var rightCard=Card(right);Place(fields,rightCard,1,0);
        bool stacked=false;
        void Reflow()
        {
            var vertical=editorScroll.Bounds.Width<644;
            var compact=editorScroll.Bounds.Height<336;
            if(vertical!=stacked)
            {
                stacked=vertical;
                fields.ColumnDefinitions=new ColumnDefinitions(vertical?"*":"1.12*,*");
                Grid.SetRow(rightCard,vertical?1:0);Grid.SetColumn(rightCard,vertical?0:1);
            }
            fields.RowDefinitions=new RowDefinitions(vertical?(compact?"251,*":"295,*"):"*");
            leftCard.MinHeight=compact?240:295;
            right.RowSpacing=compact?4:7;
            leftCard.Padding=rightCard.Padding=new Thickness(compact?9:13);
            fields.Height=vertical?(compact?620:675):Math.Max(340,editorScroll.Bounds.Height-8);
        }
        editorScroll.SizeChanged+=(_,_)=>Reflow();
        fields.Height=365;
        return fields;
    }
}
