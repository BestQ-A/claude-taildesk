using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Automation;


namespace ClaudeTailDesk;

// Draw the active hit behind the text even while the search box owns keyboard focus.
internal sealed class ReadingBox : TextBox,IReadingUnit
{
    public TextBoxBase View=>this;
    public string SearchText=>Text;
    int start=-1,length;
    public (string Key,int Part) Source {get;set;}=("",-1);
    public double FontOffset {get;init;}
    public Action<bool>? SetExpanded {get;set;}
    public bool Folded=>!double.IsPositiveInfinity(MaxHeight);
    public bool MarkedAt(int index,int count)=>start==index&&length==count;
    public IEnumerable<Rect> HitRects()
    {
        if(start<0||length<=0||start+length>Text.Length||!IsArrangeValid)yield break;
        // With custom line spacing GetCharacterIndexFromLineIndex can point to a
        // different line. Use the same character geometry as the search jump.
        var line=Rect.Empty;
        for(int i=start;i<start+length;i++){
            var a=GetRectFromCharacterIndex(i,false);
            var b=GetRectFromCharacterIndex(i,true);
            if(a.IsEmpty||b.IsEmpty)continue;
            if(!line.IsEmpty&&a.Top!=line.Top){yield return line;line=Rect.Empty;}
            line.Union(new Rect(Math.Min(a.X,b.X),a.Y,Math.Max(2,Math.Abs(b.X-a.X)),a.Height));
        }
        if(!line.IsEmpty)yield return line;
    }
    public void ResizeText(int size)
    {
        FontSize=size+FontOffset;
        TextBlock.SetLineHeight(this,FontSize+(FontOffset<0?7:10));
        if(Folded)SetFolded(true);
    }
    public void SetFolded(bool fold)
    {
        // TextBox.MaxLines measures the typeface, ignoring our larger line spacing.
        MaxHeight=fold?12*TextBlock.GetLineHeight(this):double.PositiveInfinity;
        ScrollToHome();
    }
    public void Mark(int index=-1,int count=0)
    {
        start=index;length=count;InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if(start<0)return;
        var color=new SolidColorBrush(Color.FromRgb(255,220,140));
        foreach(var rect in HitRects())dc.DrawRoundedRectangle(color,null,rect,3,3);
    }
}

public partial class MainWindow
{
    readonly List<Turn> turns=[];
    readonly List<IReadingUnit> bodyBoxes=[];
    readonly HashSet<(string Key,int Part)> expandedCodes=[];
    readonly List<(IReadingUnit box,int start,int length)> hits=[];
    readonly List<int> boundaries=[];
    Cursor? next;
    int foreign,incomplete,unseen,hitIndex=-1;
    bool deferred,arranging;
    int shown=>turns.Count;
    bool AtEnd=>Scroll.ScrollableHeight-Scroll.VerticalOffset<32;
    bool Searching=>FindBar.Visibility==Visibility.Visible&&Query.Text.Length>0;

    void ResetReading()
    {
        CloseFind();
        turns.Clear();boundaries.Clear();bodyBoxes.Clear();expandedCodes.Clear();Messages.Children.Clear();Shortlist.Children.Clear();
        foreign=incomplete=unseen=0;deferred=false;
        next=null;Older.Visibility=Notice.Visibility=Jump.Visibility=Visibility.Collapsed;
        Empty.Visibility=Visibility.Collapsed;
        Notice.Text="";
    }
    async Task Page(bool older,bool poll=false,bool forceLatest=false)
    {
        var item=chosen;
        if(item==null||older&&next==null)return;
        if(item.State=="missing"){
            pageOk=false;window=null;
            EmptyState("原记录已不可用","暂时保留本机草稿。刷新后若仍无原会话，请先复制需要保留的文字。");
            Status.Text="原会话已从索引移除。";
            return;
        }
        var res=await Request(new{action="read",id=item.Id,cursor=older?next:null});
        if(closed||item.Id!=chosen?.Id)return;
        if(res.Error!=null){
            pageOk=false;window=null;Follow.IsChecked=false;
            if(!Connection.IsDisconnect(res.Error)){Status.Text=Error(res.Error);ShowAlert(Status.Text);}
            if(shown==0)EmptyState("记录暂不可用",Status.Text);
            return;
        }
        if(!older){
            pageOk=!res.Missing&&res.Foreign==0;
            if(!pageOk)window=null;
            ShowDelivery(item.Id,res.Delivery,res.Attempt);
        }
        ShowPage(res,older,poll,forceLatest);
    }

    // A recurring read is a tail snapshot, never a command to discard older pages.
    // Require a contiguous overlap by source position AND the complete visible turn.
    static int Overlap(IReadOnlyList<Turn> current,IReadOnlyList<Turn> page)
    {
        if(page.Count==0||current.Count==0||page[0].Key.Length==0)return 0;
        for(int i=current.Count-1;i>=Math.Max(0,current.Count-page.Count);i--){
            if(current[i].Key!=page[0].Key)continue;
            for(int j=0;j<current.Count-i;j++)if(current[i+j]!=page[j])return 0;
            return current.Count-i;
        }
        return 0;
    }
    void ShowPage(Reply res,bool older,bool poll=false,bool forceLatest=false)
    {
        bool atBottom=AtEnd&&!Searching;
        var offset=Scroll.VerticalOffset;
        double height=Scroll.ExtentHeight;
        var anchor=older?ReadingAnchor():null;
        int overlap=older?0:Overlap(turns,res.Rows);
        bool append=!older&&overlap>0;
        int previous=shown;
        if(!older&&poll&&shown>0&&!append&&(!atBottom||Searching)){
            deferred=true;window=null;UpdateJump();
            Status.Text="最新页与已加载记录不连续，已保留阅读位置。";
            return;
        }
        if(!older)deferred=false;
        bool redraw=false;
        if(older){
            for(int i=0;i<boundaries.Count;i++)boundaries[i]+=res.Rows.Count;
            if(res.Seg>0&&next?.End==-1&&res.Rows.Count>0&&shown>0&&!boundaries.Contains(res.Rows.Count))
                boundaries.Insert(0,res.Rows.Count);
            turns.InsertRange(0,res.Rows);
            next=res.Next;redraw=true;
            foreign+=res.Foreign;incomplete+=res.Skipped+(res.Missing?1:0);
        }else if(append){
            if(shown==overlap){
                foreign=res.Foreign;incomplete=res.Skipped+(res.Missing?1:0);next=res.Next;
            }else{
                foreign=Math.Max(foreign,res.Foreign);incomplete=Math.Max(incomplete,res.Skipped+(res.Missing?1:0));
            }
            if(res.Rows.Count>overlap)turns.AddRange(res.Rows.Skip(overlap));
        }else{
            turns.Clear();turns.AddRange(res.Rows);boundaries.Clear();
            foreign=res.Foreign;incomplete=res.Skipped+(res.Missing?1:0);next=res.Next;redraw=true;
        }
        arranging=true;
        try{
            Older.Visibility=ShowIf(next!=null);
            var warnings=new List<string>();
            if(foreign>0)warnings.Add($"已排除 {foreign} 条会话 ID 不符的记录。");
            if(incomplete>0)warnings.Add($"{incomplete} 处记录缺失、过长或格式异常。");
            Notice.Text=string.Join("  ",warnings);
            Notice.Visibility=ShowIf(warnings.Count>0);
            Empty.Visibility=ShowIf(shown==0);
            if(shown==0)EmptyState(foreign>0?"没有可核实的会话正文":"暂无可显示的消息",
                next!=null?"可以加载更早的消息。":"仅显示能核实来源的用户和助手正文。");
            if(redraw||previous!=shown){
                if(redraw){bodyBoxes.Clear();Messages.Children.Clear();}
                for(int i=redraw?0:previous;i<shown;i++)RenderTurn(i);
                if(Searching)CollectHits(false);
                UpdateWorkspaceLinks();
                Scroll.UpdateLayout();
            }
            if(older){
                if(!RestoreAnchor(anchor))Scroll.ScrollToVerticalOffset(Math.Max(0,offset+Scroll.ExtentHeight-height));
            }
            else if(forceLatest||!poll||atBottom){
                if(!poll||forceLatest||redraw||shown>previous)Scroll.ScrollToEnd();
                unseen=0;
            }else{
                unseen+=Math.Max(0,shown-previous);
                if(redraw)Scroll.ScrollToVerticalOffset(offset);
            }
            if(!older&&forceLatest&&Searching)CloseFind();
            Scroll.UpdateLayout();
        }finally{arranging=false;}
        if(!older&&poll&&previous!=shown&&window!=null)window=null;
        if(poll&&append&&Follow.IsChecked==true&&res.Rows.Skip(overlap).Any(t=>t.Role=="assistant"))Remind();
        Status.Text=$"{HostName} · {SourceLabel} · {DateTime.Now:HH:mm:ss} · {shown} 条正文"+(next!=null?"   ·   还有更早记录":"");
        Status.ToolTip=$"{HostContext} · 仅显示核对过身份的对话正文，省略工具、思考和附件。";
        UpdateJump();
    }
    void ScrollChanged(object sender,ScrollChangedEventArgs e)
    {
        if(!active||arranging||!ReferenceEquals(e.OriginalSource,Scroll))return;
        if(AtEnd&&!Searching)unseen=0;
        UpdateJump();
    }
    void UpdateJump()
    {
        Jump.Visibility=ShowIf(shown>0&&(deferred||unseen>0||Scroll.ScrollableHeight-Scroll.VerticalOffset>220));
        Jump.Content=deferred?"↓  查看更新":unseen>0?$"↓  {unseen} 条新消息":"↓  回到最新";
        SetFooterHint();
    }
    async void JumpClick(object sender,RoutedEventArgs e)
    {
        ClearReminder();
        if(deferred){await Run("正在读取最新记录…",()=>Page(false,forceLatest:true));return;}
        CloseFind();Scroll.ScrollToEnd();unseen=0;UpdateJump();
    }

    static DateTime? LocalTime(Turn t)=>DateTimeOffset.TryParse(t.Stamp,CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal,out var dt)?dt.LocalDateTime:null;
    void RenderTurn(int index)
    {
        var t=turns[index];var local=LocalTime(t);
        if(boundaries.Contains(index))Messages.Children.Add(Marker("历史分段"));
        if(local!=null&&(index==0||LocalTime(turns[index-1])?.Date!=local.Value.Date)){
            var label=(DateTime.Today-local.Value.Date).Days switch{
                0=>"今天",1=>"昨天",_=>local.Value.ToString("yyyy 年 M 月 d 日")};
            Messages.Children.Add(Marker(label));
        }
        int first=bodyBoxes.Count;
        Messages.Children.Add(Bubble(t,local));
        for(int i=first;i<bodyBoxes.Count;i++){
            var box=bodyBoxes[i];
            box.Source=(t.Key,i-first);
            if(expandedCodes.Contains(box.Source))box.SetExpanded?.Invoke(true);
        }
    }
    static Grid Marker(string label)
    {
        var g=new Grid{Margin=new Thickness(2,6,2,15)};
        g.Children.Add(new Border{Height=1,Background=Ink("#E8EDEC"),VerticalAlignment=VerticalAlignment.Center});
        g.Children.Add(new TextBlock{Text=label,Padding=new Thickness(14,0,14,0),FontSize=12,Background=Brushes.White,
            HorizontalAlignment=HorizontalAlignment.Center,Foreground=Ink("#71817F")});
        return g;
    }
    static FrameworkElement Avatar()
    {
        var spokes=new System.Windows.Shapes.Path{
            Data=Geometry.Parse("M12,2 L12,22 M2,12 L22,12 M4.93,4.93 L19.07,19.07 M4.93,19.07 L19.07,4.93 M8.17,2.76 L15.83,21.24 M2.76,8.17 L21.24,15.83 M2.76,15.83 L21.24,8.17 M8.17,21.24 L15.83,2.76"),
            Stroke=Ink("#C15F38"),StrokeThickness=1.9,Width=24,Height=24};
        return new Border{Child=spokes,Width=31,Height=31,CornerRadius=new CornerRadius(10),Background=Ink("#FFF2EB"),
                          VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,0,11,0)};
    }
    FrameworkElement Bubble(Turn row,DateTime? local)
    {
        bool user=row.Role=="user";
        var panel=new DockPanel{Margin=user?new Thickness(54,2,0,23):new Thickness(0,0,3,24)};
        if(!user)panel.Children.Add(Avatar());
        var stack=new StackPanel{HorizontalAlignment=user?HorizontalAlignment.Right:HorizontalAlignment.Stretch};
        var top=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=user?HorizontalAlignment.Right:HorizontalAlignment.Left};
        var copy=CopyButton(row.Text,"复制此条消息");
        var time=new TextBlock{Text=local?.ToString("HH:mm")??"",ToolTip=local?.ToString("yyyy-MM-dd HH:mm:ss"),
            Foreground=Ink("#74817F"),FontSize=12,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(9,0,9,0)};
        var who=new TextBlock{Text=user?"你":"Claude",Foreground=Ink(user?"#22695F":"#293638"),
            VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold,FontSize=14};
        if(user){top.Children.Add(copy);top.Children.Add(time);top.Children.Add(who);}
        else{top.Children.Add(who);top.Children.Add(time);top.Children.Add(copy);}
        stack.Children.Add(top);
        var content=new StackPanel();
        if(user){
            content.Children.Add(BodyText(row.Text));
            stack.Children.Add(new Border{Child=content,CornerRadius=new CornerRadius(14,3,14,14),
                Background=Ink("#E9F4F0"),Padding=new Thickness(15,10,15,11),Margin=new Thickness(0,5,0,0)});
        }else{
            content.Margin=new Thickness(0,5,0,0);
            if(row.Role!="assistant")content.Children.Add(BodyText(row.Text));
            else RenderBlocks(content,MarkdownParser.Parse(row.Text));
            stack.Children.Add(content);
        }
        if(row.Clipped)stack.Children.Add(new TextBlock{Text="长消息已截断，仅能复制显示部分。",FontSize=12,
            Foreground=Ink("#97502A"),Margin=new Thickness(0,6,0,0)});
        panel.Children.Add(stack);
        return panel;
    }
    void ReadingWheel(object sender,MouseWheelEventArgs e)
    {
        if(Keyboard.Modifiers==ModifierKeys.Control)ChangeFont(prefs.FontSize+Math.Sign(e.Delta));
        else Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset-e.Delta*.76);
        e.Handled=true;
    }
    ReadingBox BodyText(string value,bool code=false)
    {
        var box=new ReadingBox{Text=value,Style=(Style)FindResource(typeof(TextBox)),IsReadOnly=true,IsUndoEnabled=false,TextWrapping=TextWrapping.Wrap,
            IsInactiveSelectionHighlightEnabled=true,AcceptsReturn=true,IsReadOnlyCaretVisible=false,
            IsTabStop=false,FontOffset=code?-1:0,IsManipulationEnabled=false,
            FontFamily=code?new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"):(FontFamily)FindResource("UI"),
            Foreground=Ink(code?"#1E414A":"#263539"),SelectionBrush=Ink("#80D6B8")};
        box.ResizeText(prefs.FontSize);
        box.PreviewMouseWheel+=ReadingWheel;
        bodyBoxes.Add(box);
        return box;
    }
    internal static IEnumerable<(bool code,string value,string lang)> Parts(string text)=>MarkdownParser.Parts(text);
    FrameworkElement CodeBox(string code,string lang)
    {
        int count=code.Count(c=>c=='\n')+1;
        var content=new StackPanel();
        var line=new DockPanel{Margin=new Thickness(14,4,10,4)};
        var b=CopyButton(code,"复制代码",true);
        DockPanel.SetDock(b,Dock.Right);line.Children.Add(b);
        var box=BodyText(code,true);
        content.Children.Add(line);
        content.Children.Add(new Border{BorderBrush=Ink("#DFE7E6"),BorderThickness=new Thickness(0,1,0,0),Padding=new Thickness(13,11,13,12),Child=box});
        if(count>18){
            Button FoldButton()=>new(){Style=(Style)FindResource("Quiet"),FontSize=12,MinHeight=26,
                Padding=new Thickness(7,1,7,1),Foreground=Ink("#12665B")};
            var head=FoldButton();
            DockPanel.SetDock(head,Dock.Right);line.Children.Add(head);
            var foot=FoldButton();
            foot.Margin=new Thickness(4,0,4,5);
            content.Children.Add(foot);
            void Expand(bool expand)
            {
                box.SetFolded(!expand);
                head.Content=expand?"收起":"展开";
                foot.Content=expand?"收起代码":$"展开全部（共 {count} 行）";
                if(expand)expandedCodes.Add(box.Source);
                else expandedCodes.Remove(box.Source);
            }
            void ToggleCode(object sender,RoutedEventArgs e)=>Expand(box.Folded);
            box.SetExpanded=Expand;
            head.Click+=ToggleCode;foot.Click+=ToggleCode;
            Expand(false);
        }
        line.Children.Add(new TextBlock{Text=$"{(lang.Length==0?"代码":lang)}  ·  {count} 行",FontWeight=FontWeights.SemiBold,
            Foreground=Ink("#526B6B"),VerticalAlignment=VerticalAlignment.Center,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis});
        return new Border{Child=content,CornerRadius=new CornerRadius(10),Background=Ink("#F5F8F8"),BorderBrush=Ink("#E0E8E7"),
            BorderThickness=new Thickness(1),Margin=new Thickness(1,11,1,11)};
    }
    Button CopyButton(string value,string label,bool showText=false)
    {
        var button=new Button{Style=(Style)FindResource(showText?"Quiet":"IconButton"),ToolTip=label,
            Content=showText?"复制代码":"\uE8C8",MinHeight=24,Height=26,Padding=showText?new Thickness(7,1,7,1):new Thickness(0),
            FontSize=showText?12:13,Foreground=Ink("#6A7D7B")};
        if(!showText)button.Width=26;
        AutomationProperties.SetName(button,label);
        button.Click+=(_,_)=>{
            try{
                if(testing){sampleCopy=value;return;}
                Clipboard.SetText(value);
                Notify(showText?"代码已复制":"消息已复制");
            }catch(System.Runtime.InteropServices.ExternalException){Notify("剪贴板正忙，请稍后再复制。");}
        };
        return button;
    }
    // A turn may be several screens tall. Preserve a visible character, not just the
    // top of its bubble, across reflow and insertion of an earlier page.
    sealed record Anchor((string Key,int Part) Source,int Index,double Y,double? TableOffset=null);
    Anchor? ReadingAnchor()
    {
        Scroll.UpdateLayout();
        if(Searching&&hitIndex>=0){
            var h=hits[hitIndex];
            var rect=h.box.GetRectFromCharacterIndex(h.start);
            if(!rect.IsEmpty){
                double y=h.box.View.TranslatePoint(rect.TopLeft,Scroll).Y;
                if(y>=0&&y+rect.Height<=Scroll.ViewportHeight)return new(h.box.Source,h.start,y);
            }
        }
        foreach(var box in bodyBoxes){
            double top=box.View.TranslatePoint(new Point(),Scroll).Y;
            if(top>=Scroll.ViewportHeight)break;
            if(top+box.View.ActualHeight<=0||box.SearchText.Length==0)continue;
            var table=(box as RichReadingBox)?.Table;
            double x=1;
            if(table!=null){
                double left=box.View.TranslatePoint(new Point(),table).X;
                if(left>=table.ViewportWidth||left+box.View.ActualWidth<=0)continue;
                x=Math.Max(1,1-left);
            }
            int index=Math.Max(0,box.GetCharacterIndexFromPoint(new Point(x,Math.Max(0,-top)),true));
            var rect=box.GetRectFromCharacterIndex(index);
            if(!rect.IsEmpty)return new(box.Source,index,top+rect.Y,table?.HorizontalOffset);
        }
        return null;
    }
    bool RestoreAnchor(Anchor? anchor)
    {
        if(anchor==null||bodyBoxes.FirstOrDefault(b=>b.Source==anchor.Source) is not IReadingUnit box)return false;
        var rect=box.GetRectFromCharacterIndex(anchor.Index);
        if(rect.IsEmpty)return false;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset+box.View.TranslatePoint(rect.TopLeft,Scroll).Y-anchor.Y);
        if(box is RichReadingBox rich){
            if(anchor.TableOffset is double x)rich.Table?.ScrollToHorizontalOffset(x);
            else rich.RevealColumn(rect);
        }
        return true;
    }
    void ChangeFont(int size)
    {
        bool atEnd=AtEnd&&!Searching;
        var anchor=atEnd?null:ReadingAnchor();
        bool saved=prefs.SetFont(size);
        if(shown>0){
            foreach(var box in bodyBoxes)box.ResizeText(prefs.FontSize);
            Scroll.UpdateLayout();
            if(atEnd)Scroll.ScrollToEnd();
            else RestoreAnchor(anchor);
            Scroll.UpdateLayout();
            if(Searching)CollectHits(false);
        }
        Toggle();
        Notify($"正文字号 {prefs.FontSize}"+(!saved?" · 仅本次有效":""));
    }
    void OpenFind()
    {
        FindBar.Visibility=Visibility.Visible;
        Query.Focus();Query.SelectAll();
        CollectHits(true);
    }
    void FindClick(object sender,RoutedEventArgs e)=>OpenFind();
    void CloseFind()
    {
        ClearHit();hits.Clear();hitIndex=-1;
        FindBar.Visibility=Visibility.Collapsed;
        Query.Clear();
    }
    void CloseFindClick(object sender,RoutedEventArgs e)=>CloseFind();
    void NextHitClick(object sender,RoutedEventArgs e)=>MoveHit(1);
    void PrevHitClick(object sender,RoutedEventArgs e)=>MoveHit(-1);
    void QueryChanged(object sender,TextChangedEventArgs e){if(active)CollectHits(true);}
    void ClearHit()
    {
        if(hitIndex<0||hitIndex>=hits.Count)return;
        hits[hitIndex].box.Mark();
    }
    void CollectHits(bool go)
    {
        int former=hitIndex;
        var previous=former>=0&&former<hits.Count?hits[former]:default;
        var term=Query.Text;
        ClearHit();hits.Clear();hitIndex=-1;
        FindHint.Visibility=ShowIf(term=="");
        if(term!=""){
            foreach(var box in bodyBoxes){
                string data=box.SearchText;
                for(int i=0;hits.Count<5000;){
                    i=data.IndexOf(term,i,StringComparison.OrdinalIgnoreCase);
                    if(i<0)break;
                    hits.Add((box,i,term.Length));
                    i+=term.Length;
                }
                if(hits.Count==5000)break;
            }
        }
        NextHit.IsEnabled=PrevHit.IsEnabled=hits.Count>0;
        MatchCount.Text=term==""?$"已加载 {shown} 条":hits.Count==0?"未找到":"";
        if(hits.Count>0){
            // Match the original transcript position and code/text part, not the
            // ordinal. A prepended page may contain the very same search term.
            int kept=!go&&previous.box!=null&&previous.box.Source.Key.Length>0
                ?hits.FindIndex(h=>h.box.Source==previous.box.Source&&h.start==previous.start&&h.length==previous.length):-1;
            hitIndex=go?0:kept>=0?kept:Math.Clamp(former,0,hits.Count-1);
            Highlight(go);
        }
    }
    void MoveHit(int delta)
    {
        if(hits.Count==0)return;
        ClearHit();hitIndex=(hitIndex+delta+hits.Count)%hits.Count;
        Highlight(true);
    }
    void Highlight(bool go)
    {
        var h=hits[hitIndex];
        if(go&&h.box.Folded)h.box.SetExpanded?.Invoke(true);
        h.box.Mark(h.start,h.length);
        MatchCount.Text=$"{hitIndex+1} / {hits.Count}"+(hits.Count==5000?"+":"");
        if(!go)return;
        Scroll.UpdateLayout();
        var rect=h.box.GetRectFromCharacterIndex(h.start);
        if(h.box is RichReadingBox rich)rich.RevealColumn(rect);
        double y=h.box.View.TranslatePoint(new Point(0,rect.IsEmpty?0:rect.Top+rect.Height/2),Scroll).Y;
        Scroll.ScrollToVerticalOffset(Math.Max(0,Scroll.VerticalOffset+y-Scroll.ViewportHeight*.5));
    }
}
