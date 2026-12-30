using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using static ClaudeTailDesk.MainWindow;

namespace ClaudeTailDesk;

internal interface IReadingUnit
{
    TextBoxBase View {get;}
    string SearchText {get;}
    (string Key,int Part) Source {get;set;}
    bool Folded=>false;
    Action<bool>? SetExpanded=>null;
    void ResizeText(int size);
    void Mark(int index=-1,int count=0);
    bool MarkedAt(int index,int count);
    IEnumerable<Rect> HitRects();
    Rect GetRectFromCharacterIndex(int index);
    int GetCharacterIndexFromPoint(Point point,bool snapToText);
}

internal sealed class RichReadingBox : RichTextBox,IReadingUnit
{
    internal static readonly FontFamily Mono=new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    static readonly (double Offset,string Color,double Before,double After)[] Styles=[
        (0,"#263539",0,0),(4,"#18292B",12,5),(2.5,"#18292B",11,4),(1,"#1E3739",9,4),
        (.5,"#244245",8,3),(0,"#385558",6,2),(0,"#385558",6,2)
    ];
    readonly List<(Run Run,int Start,int Length)> runs=[];
    readonly List<Run> code=[];
    readonly Paragraph paragraph=new(){Margin=new Thickness(0),LineStackingStrategy=LineStackingStrategy.BlockLineHeight};
    readonly int level;
    int start=-1,length;
    public TextBoxBase View=>this;
    public string SearchText {get;}
    public (string Key,int Part) Source {get;set;}=("",-1);
    internal AdornerDecorator Host {get;}=new(){ClipToBounds=true};
    internal ScrollViewer? Table {get;init;}

    internal RichReadingBox(IEnumerable<MdInline> content,int size,FontFamily font,
        Func<MdLink,string> tip,Action<MdLink,bool> follow,int heading=0,bool header=false,MdAlign align=MdAlign.Left)
    {
        IsReadOnly=true;IsDocumentEnabled=true;IsUndoEnabled=false;
        IsReadOnlyCaretVisible=false;IsInactiveSelectionHighlightEnabled=true;IsTabStop=false;
        HorizontalScrollBarVisibility=VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
        BorderThickness=Padding=new Thickness(0);Background=Brushes.Transparent;
        SelectionBrush=Ink("#80D6B8");SelectionOpacity=.55;
        level=heading;
        var style=Styles[level];
        FontFamily=font;
        FontWeight=header?FontWeights.Bold:level>0?FontWeights.SemiBold:FontWeights.Normal;
        Foreground=Ink(header?"#1B3538":style.Color);
        Host.Margin=new Thickness(0,style.Before,0,style.After);
        paragraph.TextAlignment=align switch{
            MdAlign.Center=>TextAlignment.Center,MdAlign.Right=>TextAlignment.Right,_=>TextAlignment.Left};
        var flat=new StringBuilder();
        void Build(InlineCollection output,IEnumerable<MdInline> nodes)
        {
            foreach(var node in nodes){
                if(node is MdLineBreak){
                    output.Add(new LineBreak());flat.Append('\n');continue;
                }
                if(node is MdSpan span){
                    Span formatted;
                    if(span is MdLink link){
                        var anchor=new Hyperlink{ToolTip=tip(link),Cursor=Cursors.Hand,Focusable=false,Tag=link};
                        switch(link.Kind){
                            case MdLinkKind.Session:
                                anchor.Foreground=Ink("#0F6D60");anchor.Background=Ink("#E7F4EF");
                                anchor.FontWeight=FontWeights.SemiBold;anchor.TextDecorations=null;break;
                            case MdLinkKind.RemoteFile:
                                anchor.Foreground=Ink("#175E57");anchor.Background=Ink("#F1F5F4");
                                anchor.TextDecorations=TextDecorations.Underline;break;
                            default:
                                anchor.Foreground=Ink("#15657A");anchor.TextDecorations=TextDecorations.Underline;break;
                        }
                        anchor.Click+=(_,e)=>{
                            e.Handled=true;
                            if(Selection.IsEmpty)follow(link,shiftGesture??Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                        };
                        if(link.Kind!=MdLinkKind.Session){
                            var copy=new MenuItem{Header=link.Kind==MdLinkKind.Web?"复制链接":"复制路径"};
                            var open=new MenuItem{Header="在工作区预览"};
                            copy.Click+=(_,_)=>follow(link,true);
                            open.Click+=(_,_)=>{if(Selection.IsEmpty)follow(link,false);};
                            anchor.ContextMenu=new ContextMenu{Items={copy,open}};
                        }
                        formatted=anchor;
                    }else{
                        formatted=new Span();
                        if(span is MdBold or MdBoldItalic){
                            formatted.FontWeight=FontWeights.Bold;formatted.Foreground=Ink("#142326");
                        }
                        if(span is MdItalic or MdBoldItalic)formatted.FontStyle=FontStyles.Italic;
                        if(span is MdStrike){
                            formatted.TextDecorations=TextDecorations.Strikethrough;formatted.Foreground=Ink("#6E7E80");
                        }
                    }
                    Build(formatted.Inlines,span.Children);
                    output.Add(formatted);continue;
                }
                var value=node is MdCodeSpan literal?literal.Value:((MdText)node).Value;
                if(value.Length==0)continue;
                var run=new Run(value);
                if(node is MdCodeSpan){
                    run.FontFamily=Mono;run.Foreground=Ink("#125049");run.Background=Ink("#EBF3F1");code.Add(run);
                }
                output.Add(run);
                runs.Add((run,flat.Length,value.Length));flat.Append(value);
            }
        }
        Build(paragraph.Inlines,content);
        SearchText=flat.ToString();
        Document=new FlowDocument(paragraph){PagePadding=new Thickness(0)};
        Host.Child=this;
        ResizeText(size);
    }
    public void ResizeText(int size)
    {
        FontSize=size+Styles[level].Offset;
        paragraph.LineHeight=FontSize+9.5;
        foreach(var run in code)run.FontSize=size-1;
        highlight?.InvalidateVisual();
    }

    // TextPointer offsets include Span and Run edges. Only the offsets within
    // one Run are UTF-16 indices. A LineBreak takes one index in the flat text.
    internal TextPointer? Position(int index)
    {
        if(index<0||index>SearchText.Length||runs.Count==0)return null;
        int lo=0,hi=runs.Count-1;
        while(lo<hi){
            int mid=(lo+hi+1)/2;
            if(runs[mid].Start>index)hi=mid-1;else lo=mid;
        }
        var (run,first,count)=runs[lo];
        return run.ContentStart.GetPositionAtOffset(Math.Clamp(index-first,0,count),LogicalDirection.Forward);
    }
    public int GetCharacterIndexFromPoint(Point point,bool snapToText)
    {
        var pos=GetPositionFromPoint(point,snapToText);
        if(pos==null||runs.Count==0)return -1;
        int lo=0,hi=runs.Count-1;
        while(lo<hi){
            int mid=(lo+hi)/2;
            if(pos.CompareTo(runs[mid].Run.ContentEnd)>0)lo=mid+1;else hi=mid;
        }
        var (run,first,count)=runs[lo];
        return first+Math.Clamp(run.ContentStart.GetOffsetToPosition(pos),0,count-1);
    }
    public Rect GetRectFromCharacterIndex(int index)
    {
        var pos=Position(index);
        if(pos==null||!IsArrangeValid)return Rect.Empty;
        var a=pos.GetCharacterRect(LogicalDirection.Forward);
        if(a.IsEmpty||index==SearchText.Length||SearchText[index]=='\n')return a;
        var b=pos.GetPositionAtOffset(1)?.GetCharacterRect(LogicalDirection.Backward)??Rect.Empty;
        if(b.IsEmpty||Math.Abs(a.Top-b.Top)>a.Height*.5)return a;
        return new Rect(Math.Min(a.X,b.X),a.Y,Math.Max(1,Math.Abs(b.X-a.X)),a.Height);
    }
    public IEnumerable<Rect> HitRects()
    {
        if(start<0||length<=0||start+length>SearchText.Length||!IsArrangeValid)yield break;
        var line=Rect.Empty;
        for(int i=start;i<start+length;i++){
            var rect=GetRectFromCharacterIndex(i);
            if(rect.IsEmpty)continue;
            if(!line.IsEmpty&&rect.Top>=line.Bottom){yield return line;line=Rect.Empty;}
            line.Union(rect);
        }
        if(!line.IsEmpty)yield return line;
    }
    // A local layer scrolls and clips with this cell. Never overwrite run
    // backgrounds or steal focus/selection to show the active search result.
    sealed class HitAdorner(RichReadingBox box) : Adorner(box)
    {
        static readonly Brush Fill=Ink("#94FFCC55");
        protected override void OnRender(DrawingContext dc){
            foreach(var rect in box.HitRects())dc.DrawRoundedRectangle(Fill,null,rect,2,2);
        }
    }
    HitAdorner? highlight;
    public bool MarkedAt(int index,int count)=>start==index&&length==count;
    public void Mark(int index=-1,int count=0)
    {
        start=index;length=count;
        if(highlight!=null)Host.AdornerLayer.Remove(highlight);
        highlight=null;
        if(index>=0){
            highlight=new(this){IsHitTestVisible=false};
            Host.AdornerLayer.Add(highlight);
        }
    }
    internal void RevealColumn(Rect rect)
    {
        if(Table==null||rect.IsEmpty||Table.ScrollableWidth==0)return;
        double left=TranslatePoint(new Point(),Table).X;
        if(left<0||left+ActualWidth>Table.ViewportWidth){
            double center=ActualWidth+22<=Table.ViewportWidth?ActualWidth/2:rect.X+rect.Width/2;
            Table.ScrollToHorizontalOffset(Table.HorizontalOffset+left+center-Table.ViewportWidth/2);
        }
    }

    // Own the gesture when it starts on a link. Native Hyperlink capture can
    // otherwise turn a selection drag into a click or require Ctrl+click.
    Hyperlink? pressed;
    TextPointer? selectionStart;
    Point down;
    bool suppress;
    bool? shiftGesture;
    protected override void OnPreviewMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if(Selection.IsEmpty&&LinkAt(e.GetPosition(this))?.ContextMenu is {} menu){
            e.Handled=true;
            menu.PlacementTarget=this;
            menu.Placement=PlacementMode.MousePoint;
            menu.IsOpen=true;
            return;
        }
        base.OnPreviewMouseRightButtonDown(e);
    }
    Hyperlink? LinkAt(Point point){
        for(var node=GetPositionFromPoint(point,false)?.Parent as TextElement;node!=null;node=node.Parent as TextElement)
            if(node is Hyperlink link)return link;
        return null;
    }
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if(BeginLink(e.GetPosition(this),e.ClickCount)){
            if(!CaptureMouse()){pressed=null;selectionStart=null;}
            else Focus();
            e.Handled=true;return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }
    internal bool BeginLink(Point point,int clicks,ModifierKeys? modifiers=null)
    {
        if(LinkAt(point) is not {} link)return false;
        pressed=link;down=point;
        shiftGesture=(modifiers??Keyboard.Modifiers).HasFlag(ModifierKeys.Shift);
        suppress=!Selection.IsEmpty||clicks!=1;
        selectionStart=GetPositionFromPoint(down,true);
        if(selectionStart!=null)Selection.Select(selectionStart,selectionStart);
        return true;
    }
    internal void Drag(Point p)
    {
        if(selectionStart==null||Math.Abs(p.X-down.X)<SystemParameters.MinimumHorizontalDragDistance&&
            Math.Abs(p.Y-down.Y)<SystemParameters.MinimumVerticalDragDistance)return;
        suppress=true;
        if(GetPositionFromPoint(p,true) is {} end)Selection.Select(selectionStart,end);
    }
    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if(pressed!=null&&e.LeftButton==MouseButtonState.Pressed){Drag(e.GetPosition(this));e.Handled=true;return;}
        base.OnPreviewMouseMove(e);
    }
    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if(pressed==null){base.OnPreviewMouseLeftButtonUp(e);return;}
        e.Handled=true;
        EndLink(e.GetPosition(this));
    }
    internal void EndLink(Point p)
    {
        if(pressed is not {} link)return;
        Drag(p);
        bool click=!suppress&&LinkAt(p)==link;
        pressed=null;selectionStart=null;
        if(IsMouseCaptured)ReleaseMouseCapture();
        if(click)link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent,link));
        shiftGesture=null;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        pressed=null;selectionStart=null;base.OnLostMouseCapture(e);
    }
}

public partial class MainWindow
{
    Session? LinkedSession(string target)=>all.FirstOrDefault(s=>s.Id.Equals(target[1..],StringComparison.OrdinalIgnoreCase));
    string LinkTip(MdLink link)=>link.Kind switch{
        MdLinkKind.Session=>"切换到会话："+(LinkedSession(link.Target)?.Title??link.Target[1..]),
        MdLinkKind.RemoteFile=>$"{HostName} 文件：{link.Target}（工作区预览 · Shift+左键复制路径）",
        _=>$"网页链接：{link.Target}（内置浏览器 · Shift+左键复制链接）"
    };
    void FollowLink(MdLink link,bool copy=false)
    {
        if(busy||modal||closed)return;
        if(link.Kind==MdLinkKind.Session){
            var item=LinkedSession(link.Target);
            if(item==null){Notify("未在当前会话列表中找到该会话");return;}
            if(item.Id==chosen?.Id){Notify("已在当前会话");return;}
            if(item.IsContext||!Sidebar.Items.Contains(item))RevealSession(item);
            // Use the same selection event as a sidebar click. Choose clears any
            // checked window and loads only the transcript for the selected ID.
            if(!item.IsContext&&Sidebar.Items.Contains(item)){
                Sidebar.SelectedItem=item;
                Sidebar.ScrollIntoView(item);
            }
            return;
        }
        if(copy)CopyWorkspace(link.Target,link.Kind==MdLinkKind.Web);
        else workspaceNavigation=OpenWorkspaceLink(link);
    }

    RichReadingBox Rich(IEnumerable<MdInline> content,int heading=0,ScrollViewer? table=null,
        bool header=false,MdAlign align=MdAlign.Left,bool preview=false)
    {
        var box=new RichReadingBox(content,prefs.FontSize,(FontFamily)FindResource("UI"),LinkTip,
            preview?FollowPreviewLink:FollowLink,heading,header,align){Table=table};
        if(!preview){
            box.PreviewMouseWheel+=ReadingWheel;
            bodyBoxes.Add(box);
        }
        else box.PreviewMouseWheel+=PreviewFileWheel;
        return box;
    }
    void RenderBlocks(StackPanel panel,IEnumerable<MdBlock> blocks,bool preview=false)
    {
        MdBlock? previous=null;
        foreach(var block in blocks){
            switch(block){
                case MdParagraph p:
                    var host=Rich(p.Content,preview:preview).Host;
                    if(previous is MdParagraph or MdList)host.Margin=new Thickness(0,8,0,0);
                    panel.Children.Add(host);break;
                case MdHeading h:
                    panel.Children.Add(Rich(h.Content,h.Level,preview:preview).Host);break;
                case MdHorizontalRule:
                    panel.Children.Add(new Border{Height=1,Background=Ink("#DCE6E4"),Margin=new Thickness(0,10,0,10)});break;
                case MdCodeBlock c:
                    panel.Children.Add(preview?PreviewCode(c):CodeBox(c.Code,c.Language));break;
                case MdBlockQuote q:
                    var nested=new StackPanel();
                    RenderBlocks(nested,q.Blocks,preview);
                    panel.Children.Add(new Border{Child=nested,Padding=new Thickness(12,7,12,7),
                        BorderBrush=Ink("#4D9A89"),BorderThickness=new Thickness(3,0,0,0),CornerRadius=new CornerRadius(0,6,6,0),
                        Background=Ink("#F5F9F8"),Margin=new Thickness(0,6,0,6)});break;
                case MdTable t:
                    panel.Children.Add(RenderTable(t,preview));break;
                case MdList list:
                    var rows=new StackPanel{Margin=new Thickness(0,previous is MdParagraph?6:0,0,0)};
                    RenderList(rows,list,preview);
                    panel.Children.Add(rows);break;
            }
            previous=block;
        }
    }
    // Nested lists share the outer left edge so indentation is exactly 18 DIP
    // per level, independent of the parent's marker width.
    void RenderList(StackPanel panel,MdList list,bool preview)
    {
        int digits=list.Items.Max(item=>item.Marker.Length)-1;
        foreach(var item in list.Items){
            bool numbered=item.Marker.EndsWith('.');
            string symbol=item.Checked switch{
                true=>"☑",false=>"☐",_=>numbered?item.Marker:item.VisualLevel switch{0=>"•",1=>"◦",_=>"▪"}};
            string color=item.Checked switch{true=>"#12665B",false=>"#6B7D7B",_=>numbered?"#486664":"#2D7B6E"};
            var marker=new TextBlock{Text=symbol,TextAlignment=TextAlignment.Right,Foreground=Ink(color),
                FontFamily=item.Checked==null?(FontFamily)FindResource("UI"):new FontFamily("Segoe UI Symbol"),
                Margin=new Thickness(0,0,8,0),LineStackingStrategy=LineStackingStrategy.BlockLineHeight};
            var row=new Grid{Margin=new Thickness(item.VisualLevel*18,panel.Children.Count==0?0:4,0,0)};
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(Math.Max(24,14+digits*12))});
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(marker);
            var text=new StackPanel();
            Grid.SetColumn(text,1);row.Children.Add(text);panel.Children.Add(row);
            foreach(var block in item.Blocks){
                if(block is MdList nested){
                    RenderList(panel,nested,preview);
                    text=new StackPanel{Margin=new Thickness(row.Margin.Left+row.ColumnDefinitions[0].Width.Value,0,0,0)};
                    panel.Children.Add(text);
                }else RenderBlocks(text,[block],preview);
            }
            // Follow the body size through zoom without making the marker selectable.
            var first=Descendants<RichReadingBox>(row).FirstOrDefault();
            if(first!=null){
                marker.SetBinding(TextBlock.FontSizeProperty,new System.Windows.Data.Binding("FontSize"){Source=first});
                marker.SetBinding(TextBlock.LineHeightProperty,new System.Windows.Data.Binding("LineHeight"){Source=first.Document.Blocks.FirstBlock});
            }
        }
    }
    Border RenderTable(MdTable table,bool preview)
    {
        var grid=new Grid();
        var scroll=new ScrollViewer{Content=grid,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Focusable=false,PanningMode=PanningMode.HorizontalOnly};
        if(preview)scroll.PreviewMouseWheel+=PreviewFileWheel;
        else scroll.PreviewMouseWheel+=ReadingWheel;
        // A horizontal ScrollViewer measures its child with infinite width.
        // Give star columns a finite measure, even on the first layout pass.
        grid.MinWidth=table.Columns.Length*(preview?112:146);
        grid.SetBinding(WidthProperty,new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportWidth)){Source=scroll});
        for(int c=0;c<table.Columns.Length;c++)grid.ColumnDefinitions.Add(new ColumnDefinition());
        for(int r=0;r<table.Rows.Length;r++){
            grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            var color=Ink(r==0?"#EFF6F4":r%2==1?"#FFFFFF":"#FAFDFC");
            for(int c=0;c<table.Columns.Length;c++){
                var box=Rich(table.Rows[r].Cells[c],table:scroll,header:r==0,align:table.Columns[c],preview:preview);
                box.Host.VerticalAlignment=VerticalAlignment.Center;
                var cell=new Border{Child=box.Host,Background=color,Padding=new Thickness(11,7,11,7),
                    BorderThickness=new Thickness(c==0?0:1,r==0?0:1,0,0),BorderBrush=Ink("#E4ECEA"),
                    CornerRadius=new CornerRadius(r==0&&c==0?8:0,r==0&&c==table.Columns.Length-1?8:0,
                        r==table.Rows.Length-1&&c==table.Columns.Length-1?8:0,r==table.Rows.Length-1&&c==0?8:0)};
                Grid.SetRow(cell,r);Grid.SetColumn(cell,c);
                grid.Children.Add(cell);
            }
        }
        return new Border{Child=scroll,CornerRadius=new CornerRadius(9),BorderBrush=Ink("#DCE6E4"),
            Background=Brushes.White,BorderThickness=new Thickness(1),Margin=new Thickness(0,8,0,10)};
    }
}
