using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Threading;
using System.Windows.Media;

namespace ClaudeTailDesk;
public partial class MainWindow
{
    static void Press(Button b)
    {
        if(!b.IsEnabled||b.Visibility!=Visibility.Visible)throw new InvalidOperationException("Unavailable test control");
        b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,b));
    }
    int TestCommits=>simulatedCalls.Count(s=>s=="commit");
    async Task SimulateChecks()
    {
        phase="list";
        Expect("versioned_launch",InstanceName==@"Local\ClaudeTailDesk."+ClientVersion.ToString(2)&&
            Title==HostName+" · Claude 会话 "+ClientVersion.ToString(2));
        Expect("taildesk_mutex",InstanceName==@"Local\ClaudeTailDesk.2.1");
        var assembly=typeof(MainWindow).Assembly;
        Expect("taildesk_resources",assembly.GetName().Name=="ClaudeTailDesk"&&Icon!=null&&
            new[]{"TailDesk.Reader","TailDesk.Host","TailDesk.UI"}.All(name=>assembly.GetManifestResourceInfo(name)!=null));
        await Run("offline",()=>Refresh());
        Expect("list",all.Count==10&&Sidebar.Items.Count==10&&inspectionCalls==0);
        LiveOnly.IsChecked=true;
        Expect("live_filter",Sidebar.Items.Count==4);
        Search.Text="desktop build";
        Expect("no_results",Sidebar.Items.Count==0&&NoResults.Visibility==Visibility.Visible);
        Search.Text="检查 desktop";
        Expect("multi_term",Sidebar.Items.Count==1);
        ResetFiltersNow();
        await InspectSession(all[0]);
        Expect("initial_off",turns.Count==4&&window==null&&!Stage.IsEnabled&&!SubmitOriginal.IsEnabled);
        await CheckModelPicker();
        int before=chosen!.GetHashCode();
        ChangeDraft(Example);
        Expect("stable_selection_hash",before==chosen.GetHashCode());
        Expect("close_protection",HasUnsaved);
        await InspectSession(all[2]);
        Expect("isolated",Draft.Text==""&&!Draft.CanUndo);
        ChangeDraft("second");
        Press(Pin);
        Expect("pin_keeps_target",Listed&&chosen.Id==all[2].Id&&Sidebar.SelectedIndex==0);
        DraftsOnly.IsChecked=true;
        Expect("drafts_filter",Sidebar.Items.Count==2);
        Press(ClearDraft);
        Expect("hidden_after_clear",!Listed&&!Check.IsEnabled&&Sidebar.Items.Count==1);
        Draft.Undo();
        Expect("clear_undo",Listed&&Draft.Text=="second"&&Sidebar.Items.Count==2);
        ResetFiltersNow();
        Sidebar.SelectedItem=all[0];
        Expect("real_selection_event",Listed&&chosen.Id==SampleId&&LocalText()==Example&&!Draft.CanUndo);
        Press(Find);Query.Text="回归";
        Expect("find_count",hits.Count==2&&hitIndex==0);
        Press(NextHit);Expect("find_next",hitIndex==1);
        Press(NextHit);Expect("find_wrap",hitIndex==0);
        Press(PrevHit);Expect("find_previous",hitIndex==1);
        Query.Text="absent";Expect("no_text_hit",hits.Count==0&&!NextHit.IsEnabled);
        Press(CloseFindButton);
        Expect("fenced_code",Parts("前言\n~~~ps1\nhello\n~~~\n结语").Count()==3&&
               Parts("~~~ps1\n未闭合").Single().value=="~~~ps1\n未闭合"&&
               Parts("~~~ps1\r\nfirst\r\nlast\r\n~~~").Single().value=="first\r\nlast");
        var code=Messages.Children.OfType<DockPanel>().Last();
        var copy=Descendants<Button>(code).First(b=>b.Content as string=="复制代码");
        Press(copy);
        Expect("copy_code_exact",sampleCopy=="python -B -m unittest discover -s tests -v\n& .\\tests\\button.ps1");
        Press(Descendants<Button>(code).First());
        Expect("copy_full_message",sampleCopy==turns.Last().Text);
        ChangeFont(30);Expect("zoom_max",prefs.FontSize==21&&bodyBoxes.First().View.FontSize==21);
        ChangeFont(8);Expect("zoom_min",prefs.FontSize==13);
        ChangeFont(15);
        await CheckHistory();
        await CheckMarkdown();
        CheckRichSyntax();
        await CheckRichLinks();
        await CheckRichReading();
        await CheckRichLayout();
        await InspectSession(all[0]);
        await CheckReminders();
        await CheckSync();
        await CheckDisconnects();
        await CheckDraftFlow();
        await CheckSendGate();
        await CheckDialogs();
        CheckPreferences();
        await CheckLayout();
        await CheckSessionTree();
        await CheckSessionLinks();
        await CheckWorkspace();
        await HostModelChecks.RunAsync(Expect);
        await CheckHostIsolation();
        Expect("mock_only",inspectionCalls==0&&decisions.Count==0);
        checks["mock_commits"]=TestCommits;
    }
    static IEnumerable<T> Descendants<T>(DependencyObject parent) where T:DependencyObject
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++){
            var child=VisualTreeHelper.GetChild(parent,i);
            if(child is T item)yield return item;
            foreach(var d in Descendants<T>(child))yield return d;
        }
    }
    async Task CheckHistory()
    {
        phase="timeline";
        var rows=Enumerable.Range(0,36).Select(i=>ExampleTurn(i,"assistant","相同正文")).ToList();
        ShowPage(new Reply{Rows=rows,Next=new(0,100,"test")},false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Expect("initial_bottom",AtEnd&&Scroll.ScrollableHeight>500);
        Scroll.ScrollToVerticalOffset(240);
        Scroll.UpdateLayout();
        double at=Scroll.VerticalOffset;
        var existing=bodyBoxes.First();
        ShowPage(new Reply{Rows=rows,Next=new(0,100,"test")},false,true);
        Expect("no_change_reuses_boxes",ReferenceEquals(existing,bodyBoxes.First())&&Math.Abs(Scroll.VerticalOffset-at)<2);
        ShowPage(new Reply{Rows=[..rows.Skip(1),ExampleTurn(36,"assistant","相同正文")],Next=new(0,200,"test")},false,true);
        Expect("no_jump_on_new",shown==37&&unseen==1&&Math.Abs(Scroll.VerticalOffset-at)<2&&next?.End==100);
        ShowPage(new Reply{Rows=[ExampleTurn(90,"assistant","non-contiguous")]},false,true);
        Expect("no_mixed_history",deferred&&shown==37&&turns.Last().Key=="synthetic-36"&&Jump.Visibility==Visibility.Visible);
        ShowPage(new Reply{Rows=rows,Next=new(0,100,"test")},false);
        Scroll.ScrollToTop();Scroll.UpdateLayout();
        var oldY=bodyBoxes[0].View.TranslatePoint(new Point(),Scroll).Y;
        ShowPage(new Reply{Rows=[ExampleTurn(-2,"user","earlier"),ExampleTurn(-1,"user","older")]},true);
        Scroll.UpdateLayout();
        var newY=bodyBoxes[2].View.TranslatePoint(new Point(),Scroll).Y;
        checks["anchor_delta_px"]=Math.Round(newY-oldY,2);
        Expect("prepend_anchor",Math.Abs(newY-oldY)<3&&shown==38);
        ShowPage(new Reply{Rows=rows},false,true);
        Expect("older_retained",shown==38);
        OpenFind();Query.Text="相同";MoveHit(3);
        ShowPage(new Reply{Rows=[ExampleTurn(-3,"assistant","相同正文")]},true);
        Expect("same_search_target_after_prepend",hitIndex==4&&hits.Count==37);
        ChangeFont(17);
        Expect("same_search_target_after_zoom",hitIndex==4&&hits.Count==37);
        CloseFind();ChangeFont(15);
        var edited=rows.ToList();edited[1]=edited[1] with{Text="changed"};
        Expect("changed_record_not_appended",Overlap(rows,edited)==0);
        await InspectSession(all[0]);
    }
    static IEnumerable<T> InlineElements<T>(RichReadingBox box) where T:Inline
    {
        static IEnumerable<T> Walk(InlineCollection nodes){
            foreach(var n in nodes){
                if(n is T match)yield return match;
                if(n is Span span)foreach(var child in Walk(span.Inlines))yield return child;
            }
        }
        return Walk(((Paragraph)box.Document.Blocks.FirstBlock!).Inlines);
    }
    async Task CheckMarkdown()
    {
        phase="markdown";
        const string keyword="折叠区命中";
        string Lines(int count)=>string.Join("\n",Enumerable.Range(1,count).Select(i=>$"line {i}"));
        string code=Lines(25).Replace("line 22",$"line 22 {keyword}");
        const string literal="<a href='https://invalid.example'>文本</a>\n- [链接](https://invalid.example)";
        const string user="# 原文\n> 保留\n---";
        string markdown=$"# 一级\n## 二级\n### 三级\n> 摘要\n>\n> 继续\n --- \n{literal}\n****\n___\n"+
            $"~~~ps1\n{code}\n~~~\n~~~\n{Lines(19)}\n~~~\n~~~\n{Lines(18)}\n~~~";
        var row=ExampleTurn(51,"assistant",markdown);
        ShowPage(new Reply{Rows=[ExampleTurn(50,"user",user),row],Next=new(0,100,"demo")},false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var bubble=Messages.Children.OfType<DockPanel>().Last();
        var buttons=Descendants<Button>(bubble).ToList();
        var codes=bodyBoxes.OfType<ReadingBox>().Skip(1).ToArray();
        var first=codes[0];
        var second=codes[1];
        var rich=bodyBoxes.OfType<RichReadingBox>().ToArray();
        var quote=Descendants<Border>(bubble).Single(b=>b.BorderThickness.Left==3);
        bool HeadingStyles()=>rich.Take(3).Select(b=>b.FontSize-prefs.FontSize).SequenceEqual([4d,2.5,1])&&
            rich.Take(3).All(b=>b.FontWeight==FontWeights.SemiBold)&&
            rich.Skip(3).All(b=>b.FontSize==prefs.FontSize)&&first.FontSize==prefs.FontSize-1;
        Expect("md_blocks_parsed",bodyBoxes.Count==11&&bodyBoxes[0].SearchText==user&&HeadingStyles()&&
            rich.Select(b=>b.SearchText).SequenceEqual(["一级","二级","三级","摘要","继续",literal.Split('\n')[0],"链接"])&&
            quote.BorderThickness.Left==3&&quote.BorderBrush.ToString()=="#FF4D9A89"&&quote.Background.ToString()=="#FFF5F9F8"&&
            Descendants<RichReadingBox>(quote).SequenceEqual(rich.Skip(3).Take(2))&&
            Descendants<Border>(bubble).Count(b=>b.Height==1)==3&&bodyBoxes.All(b=>b.View.IsReadOnly)&&
            Descendants<TextBlock>(bubble).Any(t=>t.Text=="•")&&
            rich.SelectMany(InlineElements<Hyperlink>).Single() is {NavigateUri:null} link&&
            link.ToolTip as string=="网页链接：https://invalid.example（内置浏览器 · Shift+左键复制链接）"&&!Descendants<Image>(bubble).Any()&&
            bodyBoxes.Select(b=>b.Source).Distinct().Count()==bodyBoxes.Count&&
            Descendants<TextBlock>(bubble).Any(t=>t.Text=="ps1  ·  25 行")&&Descendants<TextBlock>(bubble).Any(t=>t.Text=="代码  ·  18 行"));
        Press(buttons.First());
        Expect("copy_full_message",sampleCopy==row.Text);
        var copy=buttons.First(b=>b.Content as string=="复制代码");
        var head=buttons.First(b=>b.Content as string=="展开");
        var foot=buttons.First(b=>b.Content as string=="展开全部（共 25 行）");
        bool TwelveVisible(ReadingBox box){
            var last=box.GetRectFromCharacterIndex(box.Text.IndexOf("line 12",StringComparison.Ordinal));
            var hidden=box.GetRectFromCharacterIndex(box.Text.IndexOf("line 13",StringComparison.Ordinal));
            return !last.IsEmpty&&last.Bottom<=box.ActualHeight+1&&(hidden.IsEmpty||hidden.Top>=box.ActualHeight-1);
        }
        Press(copy);
        bool folded=first.Folded&&first.Text==code&&sampleCopy==code&&TwelveVisible(first);
        Press(head);UpdateLayout();sampleCopy=null;Press(copy);
        bool expanded=!first.Folded&&second.Folded&&sampleCopy==code&&foot.Content as string=="收起代码";
        Press(foot);UpdateLayout();
        Expect("code_collapse_default_and_copy",folded&&expanded&&first.Folded&&TwelveVisible(first));
        Expect("code_fold_boundaries_independent",second.Folded&&codes[2].SetExpanded==null&&!codes[2].Folded);
        Press(Find);Query.Text=keyword;UpdateLayout();
        double HitY(){
            var h=hits[hitIndex];
            var rect=h.box.GetRectFromCharacterIndex(h.start);
            return rect.IsEmpty?double.NaN:h.box.View.TranslatePoint(rect.TopLeft,Scroll).Y;
        }
        bool Target()=>hits[hitIndex].box.Source==first.Source&&hits[hitIndex].start==code.IndexOf(keyword,StringComparison.Ordinal)&&
            hits[hitIndex].box.MarkedAt(hits[hitIndex].start,keyword.Length)&&!hits[hitIndex].box.Folded;
        double y=HitY();
        var mark=first.HitRects().Single();
        Expect("code_highlight_geometry",mark.Contains(first.GetRectFromCharacterIndex(hits[hitIndex].start).TopLeft)&&
            mark.Width>first.FontSize&&Math.Abs(mark.Y-21*TextBlock.GetLineHeight(first))<2);
        Expect("find_expands_collapsed_code",hits.Count==1&&MatchCount.Text=="1 / 1"&&Target()&&
            ReferenceEquals(first,hits[0].box)&&second.Folded&&y>=0&&y+TextBlock.GetLineHeight(first)<=Scroll.ViewportHeight);
        ChangeFont(19);
        bool zoom=HeadingStyles()&&Target()&&Math.Abs(HitY()-y)<3&&TwelveVisible(second);
        ShowPage(new Reply{Rows=[ExampleTurn(49,"assistant","## 更早\n"+keyword)]},true);
        Expect("md_zoom_and_prepend_stable",zoom&&hitIndex==1&&hits.Count==2&&Target()&&Math.Abs(HitY()-y)<3&&
            bodyBoxes.Single(b=>b.Source==second.Source).Folded);
        Press(NextHit);Press(NextHit);UpdateLayout();
        Expect("md_search_wrap_visible",Target()&&HitY()>=0&&HitY()+TextBlock.GetLineHeight(first)<=Scroll.ViewportHeight);
        CloseFind();ChangeFont(15);
        await InspectSession(all[0]);
    }
    static void ClickLink(Hyperlink link)=>link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent,link));
    RichReadingBox[] RichSample(string markdown)
    {
        ShowPage(new Reply{Rows=[ExampleTurn(501,"assistant",markdown)]},false);
        UpdateLayout();
        return bodyBoxes.OfType<RichReadingBox>().ToArray();
    }
    static bool BoldInk(Run run)=>run.FontWeight==FontWeights.Bold&&run.Foreground.ToString()=="#FF142326";
    static bool CodeInk(Run run)=>run.FontFamily==RichReadingBox.Mono&&run.Foreground.ToString()=="#FF125049"&&
        run.Background.ToString()=="#FFEBF3F1";
    void CheckRichSyntax()
    {
        phase="rich_syntax";
        string[] bold=["渲染管线 V1 已完成首版交付并通过独立复核。","示例代理：","「通用配置」","重点",
            "现在不仅能解析基础语法，还能准确处理全角标点紧邻粗体的排版场景。","前空格","后空格","首尾","下划线"];
        const string styles="**渲染管线 V1 已完成首版交付并通过独立复核。**\n**示例代理：** 我没改过\n"+
            "**「通用配置」**（**重点**）**现在不仅能解析基础语法，还能准确处理全角标点紧邻粗体的排版场景。**\n"+
            "** 前空格** **后空格 ** ** 首尾 ** __下划线__\n*斜体* _另一种_ ***粗斜*** ~~删除~~\n"+
            "`**not bold**` `` a `b` **c** `` `   `\n"+@"C:\Program Files\App";
        var box=RichSample(styles).Single();
        var runs=InlineElements<Run>(box).ToArray();
        string[] negative=["foo_bar_baz","2 * 3 * 4","孤立的 **","*未闭合","~~未闭合","****","____","~~~~","** **","**  **"];
        Expect("md_cjk_bold_and_inline_styles",bold.All(s=>runs.Any(r=>r.Text.Trim()==s&&BoldInk(r)))&&
            runs.Count(r=>r.FontStyle==FontStyles.Italic)==3&&runs.Any(r=>r.Text=="粗斜"&&r.FontStyle==FontStyles.Italic&&BoldInk(r))&&
            InlineElements<Span>(box).Any(s=>s.TextDecorations==TextDecorations.Strikethrough&&s.Foreground.ToString()=="#FF6E7E80")&&
            runs.Where(CodeInk).Select(r=>r.Text).SequenceEqual(["**not bold**","a `b` **c**","   "])&&
            runs.Where(CodeInk).All(r=>r.FontSize==14&&r.FontWeight==FontWeights.Normal)&&box.SearchText.EndsWith(@"C:\Program Files\App")&&
            negative.All(s=>MarkdownParser.Inlines(s).All(n=>n is MdText)&&string.Concat(MarkdownParser.Inlines(s).Cast<MdText>().Select(t=>t.Value))==s));
        var comparisons=RichSample("**延迟 < 3px** 且 **状态 > 0**\n要求耗时 < 300ms，并用 `foo` 检查长度 > 0\n"+
            "当 x < 10 时参考 [设计](docs/a.md)，y > 20 时停止\n若 a < b，don't 修改 **核心** > 0\n打开 <a 未闭合 且 **重点**").Single();
        var comparisonRuns=InlineElements<Run>(comparisons).ToArray();
        Expect("md_comparisons_preserve_inlines",comparisons.SearchText=="延迟 < 3px 且 状态 > 0\n要求耗时 < 300ms，并用 foo 检查长度 > 0\n"+
            "当 x < 10 时参考 设计，y > 20 时停止\n若 a < b，don't 修改 核心 > 0\n打开 <a 未闭合 且 重点"&&
            comparisonRuns.Where(BoldInk).Select(r=>r.Text).SequenceEqual(["延迟 < 3px","状态 > 0","核心","重点"])&&
            comparisonRuns.Where(CodeInk).Select(r=>r.Text).SequenceEqual(["foo"])&&
            InlineElements<Hyperlink>(comparisons).Single() is {NavigateUri:null,
                ToolTip:string fileTip}&&fileTip==$"{HostName} 文件：docs/a.md（工作区预览 · Shift+左键复制路径）");
        string[] literalTags=["<!-- > **不加粗** [链接](a.md) -->","<!DOCTYPE html>","<?xml value='**原样** >'?>",
            "<a disabled id=ref _title = 'a < b'>[链接](docs/a.md)</a>",
            "<x-note data-id='1 > 0'>**原样** https://evil.test/</X-NOTE  >","<br />","<img :src='https://evil.test/'>",
            "<div>**原样**<b>内层</b>[链接](a.md)</div>","<script>if (a < b) alert('https://evil.test/')</script>"];
        string[] invalidTags=["<3","<a+b","<a 3","<a /x","</a x","</1","<!1","<?1","<!--","<a title='未闭合",
            "x<limit and","<a class='x' other","<a id=1 !bad"];
        Expect("md_html_literal_boundaries",literalTags.All(s=>MarkdownParser.Inlines(s+" **外部**") is
                [MdText prefix,MdBold {Children:[MdText {Value:"外部"}]}]&&prefix.Value==s+" ")&&
            invalidTags.All(s=>MarkdownParser.Inlines(s+" **重点** > 0") is
                [MdText prefix,MdBold {Children:[MdText {Value:"重点"}]},MdText {Value:" > 0"}]&&prefix.Value==s+" "));
        var natural=RichSample("第一行\n第二行\\* \\_ \\` \\[ \\] \\( \\) \\| \\~ \\\\\n第三行\n\n下一段");
        Expect("md_breaks_escapes_and_rules",natural.Length==2&&natural[0].SearchText=="第一行\n第二行* _ ` [ ] ( ) | ~ \\\n第三行"&&
            InlineElements<LineBreak>(natural[0]).Count()==2&&natural[1].Host.Margin.Top==8&&
            MarkdownParser.Parse("- - -\n* * *\n_ _ _").OfType<MdHorizontalRule>().Count()==3);
        var headings=RichSample(string.Join("\n",Enumerable.Range(1,6).Select(i=>new string('#',i)+" **标题** `code` [资料](a.md) ##")));
        Expect("md_headings_h1_to_h6_inline",headings.Select(b=>b.FontSize-prefs.FontSize).SequenceEqual([4d,2.5,1,.5,0,0])&&
            headings.Select(b=>b.Host.Margin.Top).SequenceEqual([12d,11,9,8,6,6])&&
            headings.All(h=>h.SearchText=="标题 code 资料"&&h.FontWeight==FontWeights.SemiBold&&
                InlineElements<Run>(h).Any(BoldInk)&&InlineElements<Run>(h).Any(CodeInk)&&InlineElements<Hyperlink>(h).Single().NavigateUri==null));

        const string list="- **前缀：** 内容\n  第二行 `code`\n  * 子项\n    + 孙项\n      - 三层\n        - 四层\n"+
            "1. 有序一\n2. 有序二\n- [ ] 待办\n- [x] [完成](ok.md)\n- [X] 核对";
        var items=RichSample(list);
        var markers=Descendants<Grid>(Messages).Where(g=>g.ColumnDefinitions.Count==2&&g.Children[0] is TextBlock).ToArray();
        Expect("md_lists_nested_and_tasks",items.Length==10&&items[0].SearchText=="前缀： 内容\n第二行 code"&&
            InlineElements<Run>(items[0]).Any(BoldInk)&&InlineElements<Run>(items[0]).Any(CodeInk)&&
            InlineElements<Hyperlink>(items[8]).Single().NavigateUri==null&&
            markers.Select(g=>((TextBlock)g.Children[0]).Text).SequenceEqual(["•","◦","▪","▪","▪","1.","2.","☐","☑","☑"])&&
            markers.Take(5).Select(g=>g.Margin.Left).SequenceEqual([0d,18,36,54,54])&&
            markers.All(g=>g.ColumnDefinitions[0].Width.IsAbsolute&&Grid.GetColumn(g.Children[1])==1)&&
            MarkdownParser.Parse("\t- 子项").Single() is MdList {Items:[{VisualLevel:1}]}&&
            MarkdownParser.Parse("123456789. 合法\n1234567890. 超长") is [MdList,MdParagraph]);
        Expect("md_list_indent_steps",new[]{2,3,4}.All(spaces=>{
            var root=spaces==3?"1.":"-";
            var lines=Enumerable.Range(0,5).Select(n=>new string(' ',n*spaces)+(n==0?root:"-")+" 第"+n+"级");
            RichSample(string.Join("\n",lines));
            var rows=Descendants<Grid>(Messages).Where(g=>g.ColumnDefinitions.Count==2&&g.Children[0] is TextBlock).ToArray();
            return rows.Select(g=>g.Margin.Left).SequenceEqual([0d,18,36,54,54])&&
                rows.Select(g=>((TextBlock)g.Children[0]).Text).SequenceEqual([spaces==3?"1.":"•","◦","▪","▪","▪"]);
        }));

        const string table="| **名称** | 输入 | 数值 |\n| :- | :---: | -: |\n"+
            "| [链接](a.md) | `a | b` | c\\|d |\n| *斜体* | ~~删除~~ |\n| 甲 | 乙 | 丙 | 丁 |";
        var cells=RichSample(table);
        var model=(MdTable)MarkdownParser.Parse(table).Single();
        string[] rejected=["A | B","[链接1](a.html) | [链接2](b.html)","A | B\n---","A | B\n- | abc",
            "A | B\n- | :","A | B\n- | - | -","`a | b`\n|--|","a\\|b\n|--|"];
        Expect("md_table_gfm_and_pipe_escape",model.Columns.SequenceEqual([MdAlign.Left,MdAlign.Center,MdAlign.Right])&&
            model.Rows.Length==4&&cells.All(b=>b.Table!=null)&&cells.Take(3).All(b=>b.FontWeight==FontWeights.Bold)&&
            cells.Select(b=>b.SearchText).SequenceEqual(["名称","输入","数值","链接","a | b","c|d","斜体","删除","","甲","乙","丙"])&&
            cells.Take(3).Select(b=>b.Document.Blocks.FirstBlock!.TextAlignment).SequenceEqual([TextAlignment.Left,TextAlignment.Center,TextAlignment.Right])&&
            InlineElements<Hyperlink>(cells[3]).Single().NavigateUri==null&&InlineElements<Run>(cells[4]).Any(CodeInk)&&
            InlineElements<Run>(cells[6]).Single().FontStyle==FontStyles.Italic&&InlineElements<Span>(cells[7]).Single().TextDecorations==TextDecorations.Strikethrough&&
            rejected.All(s=>!MarkdownParser.Parse(s).OfType<MdTable>().Any()));
        var quote=RichSample("> **说明** `code` [文档](a.md)\n> - 子项\n> > #### 内层\n> > A | B\n> > - | -\n> > 1 | 2");
        var deep=MarkdownParser.Parse(new string('>',64)+"尾").Single();
        int depth=0;
        while(deep is MdBlockQuote q){depth++;deep=q.Blocks.Single();}
        Expect("md_blockquote_nested_rich",depth==6&&deep is MdParagraph {Content:[MdText text]}&&text.Value==new string('>',58)+"尾"&&
            Descendants<Border>(Messages).Count(b=>b.BorderBrush?.ToString()=="#FF4D9A89")==2&&
            quote.Select(b=>b.SearchText).SequenceEqual(["说明 code 文档","子项","内层","A","B","1","2"])&&
            InlineElements<Run>(quote[0]).Any(BoldInk)&&InlineElements<Run>(quote[0]).Any(CodeInk)&&
            InlineElements<Hyperlink>(quote[0]).Single().NavigateUri==null&&quote.Last().Table!=null);
        const string extended="   ````markdown\n```\ntext\n```\n   `````  \n~~~sh\nx\n~~~~\n```\ny\n```";
        var blocks=MarkdownParser.Parse(extended).OfType<MdCodeBlock>().ToArray();
        Expect("md_fenced_code_extended",blocks.Length==3&&blocks[0]==new MdCodeBlock("```\ntext\n```","markdown")&&
            blocks[1]==new MdCodeBlock("x","sh")&&blocks[2]==new MdCodeBlock("y","")&&
            Parts(extended).SequenceEqual(blocks.Select(b=>(true,b.Code,b.Language)))&&
            MarkdownParser.Parse("````\n```\n# 后文") is [MdParagraph,MdHeading]&&
            !Parts("    ~~~\nx\n    ~~~").Any(b=>b.code)&&!Parts("~~~\nx\n~~~ 不是闭合").Any(b=>b.code));
        string[] attacks=[new('*',20000),new('[',20000),new('|',20000),new string('>',64)+new string('a',19936),
            string.Concat(Enumerable.Repeat("**x [",4000)),string.Concat(Enumerable.Repeat("```x\n",4000)),
            string.Concat(Enumerable.Repeat("<a ",6000)),new string('<',20000),
            string.Concat(Enumerable.Repeat("<a ",20000))+">",string.Concat(Enumerable.Repeat("<!-- >",3000)),
            string.Concat(Enumerable.Repeat("<a title='",2000))+">"];
        var watch=System.Diagnostics.Stopwatch.StartNew();
        bool bounded=attacks.All(s=>MarkdownParser.Parse(s).Length>0);
        watch.Stop();
        checks["md_adversarial_ms"]=watch.Elapsed.TotalMilliseconds;
        Expect("md_parser_dos_bounded",bounded&&watch.Elapsed.TotalMilliseconds<300);
    }
    async Task CheckRichLinks()
    {
        phase="rich_links";
        int before=simulatedCalls.Count;
        int workspaceBefore=workspaceCalls.Count;
        const string inert="<a href=\"https://evil.test\">文本</a>\n<script>alert(1)</script>\n"+
            "<a title=\"a > b\" href=\"https://evil.test/\">https://evil.test/</a>\n"+
            "![多层](https://evil.test/path(a(b))) [x](javascript:f(g(https://evil.test)))\n"+
            "<img src='file:///C:/private.png'> <br> ![图](https://evil.test/a.png)\n"+
            "[x](javascript:alert(1)) [x](cmd:/c calc) [x](powershell:x) [x](ms-msdt:id) [x](data:text/html,x)\n"+
            "[x](VbScript:op) [x](mailto:x) [x](tel:123) [x](custom://server/f) [x](#local_bad) [x](https://)";
        var safe=RichSample(inert).Single();
        Expect("md_security_html_and_schemes_inert",safe.SearchText==inert&&
            !InlineElements<Hyperlink>(safe).Any()&&!InlineElements<InlineUIContainer>(safe).Any()&&
            !Descendants<Image>(Messages).Any()&&before==simulatedCalls.Count&&workspaceBefore==workspaceCalls.Count);
        bool CopiesTarget(Hyperlink link,string target,bool web=false)
        {
            if(link.NavigateUri!=null||link.Command!=null||
                link.ContextMenu?.Items.OfType<MenuItem>().SingleOrDefault(item=>Equals(item.Header,web?"复制链接":"复制路径")) is not {} copy||
                !link.ContextMenu.Items.OfType<MenuItem>().Any(item=>Equals(item.Header,"在工作区预览")))return false;
            sampleCopy=null;
            copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,copy));
            return sampleCopy==target&&
                link.ToolTip as string==(web?$"网页链接：{target}（内置浏览器 · Shift+左键复制链接）":
                    $"{HostName} 文件：{target}（工作区预览 · Shift+左键复制路径）")&&
                ToastText.Text==(web?"已复制网页链接":"已复制远端路径")&&Toast.IsVisible;
        }
        var locations=RichSample("[函数](src/app.ts:43:10) [段落](docs/spec.md:12-28)").Single();
        var locationLinks=InlineElements<Hyperlink>(locations).ToArray();
        Expect("md_remote_file_locations",locations.SearchText=="函数 段落"&&locationLinks.Length==2&&
            CopiesTarget(locationLinks[0],"src/app.ts:43:10")&&CopiesTarget(locationLinks[1],"docs/spec.md:12-28")&&
            simulatedCalls.Count==before&&workspaceCalls.Count==workspaceBefore&&
            new[]{@"C:\src\app.ts:43:10","D:/docs/spec.md:12-28","app.ts:2:3",@"src\file:0-9"}.All(s=>
                MarkdownParser.Classify(s,out var target)==MdLinkKind.RemoteFile&&target==s));
        string[] invalidLocations=["javascript:123","javascript:12:34","cmd:/c","vbscript:foo","ms-msdt:id","data:text/html,x",
            "custom://server/path:12-28","custom:12-28","x://host/file:1","README","README:12:34","file.md:","file.md::3","file.md:1:",
            "file.md:1-","file.md:-2","file.md:1:2:3","file.md:1-2:3","file.md:1:2-3","file.md:１:2","file.md:1a",@"C:\app.ts:2:x"];
        Expect("md_remote_file_invalid_locations_inert",invalidLocations.All(s=>{
            var source=$"[x]({s})";
            return MarkdownParser.Classify(s,out _)==null&&MarkdownParser.Inlines(source) is [MdText literal]&&literal.Value==source;
        }));
        const string body="前文 `value` [**设计评审**](docs/spec/overview.md:43) [配置](file:///C:/Program%20Files/sample.toml)\n"+
            "[手册](https://example.invalid/docs) https://example.invalid/guide(2)。\n"+
            "[`config.toml`](../config.toml) [附录](<dir/file(1).md>) [索引](E:/proj/a.md:12) [日志](C:\\foo\\bar.txt)";
        var box=RichSample(body).Single();
        var links=InlineElements<Hyperlink>(box).ToArray();
        string[] targets=["docs/spec/overview.md:43",@"C:\Program Files\sample.toml","https://example.invalid/docs",
            "https://example.invalid/guide(2)","../config.toml","dir/file(1).md","E:/proj/a.md:12",@"C:\foo\bar.txt"];
        bool copied=links.Length==targets.Length;
        for(int i=0;i<targets.Length&&copied;i++)copied=CopiesTarget(links[i],targets[i],i is 2 or 3);
        Point CharacterPoint(int index)
        {
            var rect=box.GetRectFromCharacterIndex(index);
            return new(rect.Left+rect.Width*.3,rect.Top+rect.Height*.5);
        }
        bool ShiftCopies(string label,string target)
        {
            sampleCopy=null;
            var hit=CharacterPoint(box.SearchText.IndexOf(label,StringComparison.Ordinal)+1);
            bool began=box.BeginLink(hit,1,ModifierKeys.Shift);
            box.EndLink(hit);
            return began&&sampleCopy==target;
        }
        bool shifted=ShiftCopies("设计评审",targets[0])&&ShiftCopies("手册",targets[2]);
        sampleCopy=null;
        const string selected="前文 value 设计评审";
        box.Selection.Select(box.Position(0)!,box.Position(selected.Length)!);
        ClickLink(links[0]);
        bool selectedSafe=sampleCopy==null&&!box.Selection.IsEmpty&&before==simulatedCalls.Count&&
            workspaceBefore==workspaceCalls.Count&&box.SearchText==selected+" 配置\n手册 https://example.invalid/guide(2)。\nconfig.toml 附录 索引 日志";
        Expect("md_rich_selection_continuous",box.Selection.Text==selected&&!InlineElements<InlineUIContainer>(box).Any()&&
            box.IsReadOnly&&box.IsDocumentEnabled&&!box.IsUndoEnabled&&box.IsInactiveSelectionHighlightEnabled&&
            !box.IsTabStop&&!box.IsReadOnlyCaretVisible&&InlineElements<Run>(box).Any(r=>r.Text=="设计评审"&&BoldInk(r))&&
            InlineElements<Run>(box).Any(r=>r.Text=="config.toml"&&CodeInk(r)));
        var point=CharacterPoint(box.SearchText.IndexOf("设计评审",StringComparison.Ordinal)+1);
        bool suppressed=box.BeginLink(point,1,ModifierKeys.None);
        box.EndLink(point);
        suppressed&=sampleCopy==null&&workspaceBefore==workspaceCalls.Count;
        bool dragged=box.BeginLink(point,1,ModifierKeys.None);
        box.Drag(CharacterPoint(1));
        dragged&=box.Selection.Text.Contains("value");
        box.EndLink(point);
        dragged&=sampleCopy==null&&workspaceBefore==workspaceCalls.Count;
        box.Selection.Select(box.Document.ContentStart,box.Document.ContentStart);
        bool tapped=box.BeginLink(point,1,ModifierKeys.None);
        box.EndLink(point);
        await workspaceNavigation;
        UpdateLayout();
        bool fileOpened=sampleCopy==null&&FilesPane.IsVisible&&filePath=="docs/spec/overview.md"&&fileStart==43&&
            workspaceCalls.Count>workspaceBefore;
        Expect("md_link_drag_and_release",suppressed&&dragged&&tapped&&fileOpened&&simulatedCalls.Count==before);
        ClickLink(links[2]);
        await workspaceNavigation;
        UpdateLayout();
        bool webOpened=sampleCopy==null&&WebPane.IsVisible&&webHost is SyntheticWebPreviewHost&&webHost.CurrentUrl==targets[2];
        async Task<bool> Fallback(Hyperlink link,string original)
        {
            sampleCopy=null;
            ClickLink(link);
            await workspaceNavigation;
            return sampleCopy==original&&Toast.IsVisible&&ToastText.Text.Contains("复制")&&
                link.NavigateUri==null&&link.Command==null;
        }
        bool outside=await Fallback(links[4],targets[4]);
        var missing=InlineElements<Hyperlink>(RichSample("[缺失文件](missing.md)").Single()).Single();
        bool absent=await Fallback(missing,"missing.md");
        Expect("md_link_file_and_web_copy_safe",copied&&shifted&&selectedSafe&&fileOpened&&webOpened&&outside&&absent&&
            before==simulatedCalls.Count);
        SetInspector(false);
        UpdateLayout();
        string[] bad=["#local_"+new string('0',36),"#local_00000000-0000-4000-8000-00000000000g","#"+SampleId+"x",
            "https:// bad","file:bad","javascript:123","vbscript:foo","cmd:/a","ms-msdt:/x","ftp://example.invalid","file:///C:/a%0ab"];
        string[] paths=["sample-project/02_TEMPLATES/DESIGN_REVIEW.md:43","../config.toml","6_sample_project/research/demo-report/coordinates.html",
            @"C:\Program Files\App","E:/proj/a.md:12"];
        Expect("md_target_whitelist_and_punctuation",bad.All(s=>MarkdownParser.Classify(s,out _)==null)&&
            paths.All(s=>MarkdownParser.Classify(s,out var path)==MdLinkKind.RemoteFile&&path==s)&&
            "。！？，、；：）」』】》.,;:)]>".All(c=>MarkdownParser.Inlines("https://a.test/a"+c) is [MdLink {Target:"https://a.test/a"},MdText])&&
            MarkdownParser.Inlines("**内含 `code` 与 [链接](b.md)**") is [MdBold {Children:[MdText,MdCodeSpan,MdText,MdLink]}]);

        const string user="**加粗** [a](b.md)\n| a | b |\n| - | - |\n# 标题";
        const string source="first\r\n    **literal**\r\n```\r\nlast  ";
        const string rich="### **说明**\n- `data` [路径](a.md)\n\n| a | b |\n|-|-|\n| x | y |\n````md\r\n"+source+"\r\n````";
        ShowPage(new Reply{Rows=[ExampleTurn(510,"user",user),ExampleTurn(511,"assistant",rich)]},false);
        UpdateLayout();
        var bubbles=Messages.Children.OfType<DockPanel>().ToArray();
        Expect("md_user_bubble_stays_literal",bodyBoxes[0] is ReadingBox {Text:user,IsReadOnly:true}&&
            !Descendants<RichReadingBox>(bubbles[0]).Any()&&Descendants<ReadingBox>(bubbles[0]).Count()==1);
        var buttons=Descendants<Button>(bubbles[1]).ToList();
        Press(buttons.Single(b=>b.ToolTip as string=="复制此条消息"));
        bool original=sampleCopy==rich;
        Press(buttons.Single(b=>b.ToolTip as string=="复制代码"));
        Expect("md_copy_full_and_code_exact",original&&sampleCopy==source&&bodyBoxes.Last().SearchText==source&&simulatedCalls.Count==before);
    }
    async Task CheckSessionLinks()
    {
        phase="rich_session_links";
        Home();fakeList=TreeExamples();fakeRows=null;
        prefs.SetHideArchived(false);
        prefs.SetNodeCollapsed(fakeList[4].Id,true);
        ResetFiltersNow();await LoadList();
        var root=all[0];var child=all[2];var archived=all[5];
        await InspectSession(child);
        Hyperlink SessionLink(string id)=>InlineElements<Hyperlink>(RichSample($"[查看](#{id})").Single()).Single();
        int before=simulatedCalls.Count;
        var current=SessionLink(child.Id);
        ClickLink(current);
        bool same=ToastText.Text=="已在当前会话"&&chosen==child;
        ClickLink(SessionLink(SampleId[..^3]+"999"));
        bool missing=ToastText.Text=="未在当前会话列表中找到该会话"&&chosen==child;
        var link=SessionLink(archived.Id);
        modal=true;ClickLink(link);modal=false;
        busy=true;ClickLink(link);busy=false;
        var selected=bodyBoxes.OfType<RichReadingBox>().Single();
        selected.SelectAll();ClickLink(link);
        bool guarded=chosen==child&&simulatedCalls.Count==before;
        selected.Selection.Select(selected.Document.ContentStart,selected.Document.ContentStart);
        bool folded=all[4].TreeCollapsed&&!Sidebar.Items.Contains(archived);
        fakeRows=[ExampleTurn(321,"assistant","归档目标正文")];
        ClickLink(link);
        bool Opened(Session item,string text)=>Listed&&chosen==item&&ReferenceEquals(Sidebar.SelectedItem,item)&&
            turns.Single().Text==text&&window==null&&Follow.IsChecked==false;
        bool revealed=folded&&Opened(archived,"归档目标正文")&&!all[4].TreeCollapsed&&!CanControl(archived);
        Search.Text="首帧 render";
        bool context=root.IsContext;
        fakeRows=[ExampleTurn(322,"assistant","根会话正文")];
        ClickLink(SessionLink(root.Id));
        bool unfiltered=Opened(root,"根会话正文")&&Search.Text==""&&!root.IsContext;
        ClickSetting(HideArchived);
        bool hidden=!Sidebar.Items.Contains(archived);
        fakeRows=[ExampleTurn(323,"assistant","重新显示已归档")];
        ClickLink(SessionLink(archived.Id));
        Expect("md_link_session_jump_and_reveal",same&&missing&&guarded&&revealed&&context&&unfiltered&&hidden&&
            Opened(archived,"重新显示已归档")&&!prefs.HideArchived&&link.NavigateUri==null&&
            link.ToolTip as string=="切换到会话："+archived.Title&&simulatedCalls.Skip(before).SequenceEqual(["read","read","read"]));
    }
    int AmberPixels(RichReadingBox box,Rect area)
    {
        // Sample the composed window at the actual hit, including the code or
        // table background. Nested visuals can carry non-zero scroll transforms.
        var frame=(FrameworkElement)Content;
        var p=box.TranslatePoint(area.TopLeft,frame);
        var region=new Int32Rect((int)p.X,(int)p.Y,(int)area.Width,(int)area.Height);
        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth),
            (int)Math.Ceiling(frame.ActualHeight),96,96,PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var pixels=new byte[region.Width*region.Height*4];
        bitmap.CopyPixels(region,pixels,region.Width*4,0);
        int count=0;
        for(int i=0;i<pixels.Length;i+=4)
            if(pixels[i+2]>120&&pixels[i+2]-pixels[i]>60&&pixels[i+1]-pixels[i]>30)count++;
        return count;
    }
    async Task CheckRichReading()
    {
        phase="rich_find";
        const string term="命中";
        var code=string.Join("\n",Enumerable.Range(1,24).Select(i=>i==22?"line 22 命中":"line "+i));
        var paragraph=string.Concat(Enumerable.Repeat("中文长段落中的 **阅读位置** 和 `offset` 应跟随原字符。",24));
        var markdown=paragraph+"\n\n普通命中 **加粗命中** `命中`\n跨**样式**`连续`[查找](a.md)\n"+
            "- 列表命中\n> 引用命中\n"+
            "第一列 | 第二列 | 第三列 | 第四列 | 命中表头\n-|-|-|-|-\n"+
            "甲 | 乙 | 丙 | 丁 | `命中`\n~~~ps1\n"+code+"\n~~~\n"+paragraph;
        ShowPage(new Reply{Rows=[ExampleTurn(521,"assistant",markdown)],Next=new(0,100,"demo")},false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var folded=bodyBoxes.OfType<ReadingBox>().Single();
        bool beganFolded=folded.Folded;
        Press(Find);Query.Text=bodyBoxes[0].SearchText[..120];UpdateLayout();
        var wrappedRects=hits[0].box.HitRects().ToArray();
        Expect("md_find_wrapped_rects",wrappedRects.Length>=2&&
            wrappedRects.Zip(wrappedRects.Skip(1)).All(pair=>pair.First.Bottom<=pair.Second.Top)&&
            wrappedRects.All(r=>r.Width>0&&r.Left>=0&&r.Right<=hits[0].box.View.ActualWidth+1));
        Query.Text="跨样式连续查找";UpdateLayout();
        var cross=hits.Single();
        var crossRect=cross.box.HitRects().Single();
        Expect("md_find_across_inline_boundaries",crossRect.Width>80&&crossRect.Top>20&&
            crossRect.Contains(cross.box.GetRectFromCharacterIndex(cross.start).TopLeft)&&
            crossRect.Contains(cross.box.GetRectFromCharacterIndex(cross.start+cross.length-1).TopLeft));
        Query.Text=term;UpdateLayout();
        bool MatchVisible(){
            var h=hits[hitIndex];
            var rects=h.box.HitRects().ToArray();
            var bounds=new Rect(-1,-1,h.box.View.ActualWidth+2,h.box.View.ActualHeight+2);
            bool visible=rects.Length>0&&h.box.MarkedAt(h.start,h.length)&&rects.All(r=>{
                var p=h.box.View.TranslatePoint(r.TopLeft,Scroll);
                return bounds.Contains(r)&&r.Width>5&&r.Height>5&&p.Y>=-1&&p.Y+r.Height<=Scroll.ViewportHeight+1&&
                    p.X>=-1&&p.X+r.Width<=Scroll.ViewportWidth+1;
            });
            if(!visible)checks["md_missed_rect"]=new{hitIndex,rects=rects.Select(r=>r.ToString()),bounds=bounds.ToString()};
            return visible;
        }
        bool allVisible=hits.Count==8&&beganFolded&&hitIndex==0;
        int tested=0;
        for(int i=0;i<hits.Count;i++){
            allVisible&=hitIndex==i&&MatchVisible();
            if(i is 2 or 5 or 6){
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var b=(RichReadingBox)hits[i].box;
                var original=InlineElements<Run>(b).Select(r=>r.Background).ToArray();
                var area=b.HitRects().Single();
                int on=AmberPixels(b,area);
                bool layer=b.Host.AdornerLayer.GetAdorners(b)?.Single().IsHitTestVisible==false;
                ClearHit();UpdateLayout();
                int off=AmberPixels(b,area);
                bool style=InlineElements<Run>(b).Select(r=>r.Background).SequenceEqual(original)&&
                    (i==5?b.FontWeight==FontWeights.Bold:InlineElements<Run>(b).Any(CodeInk));
                checks["md_overlay_"+i]=new{on,off,layer,style};
                Expect("md_rich_overlay_pixels",layer&&on>55&&off==0&&style);
                tested++;
            }
            Press(NextHit);UpdateLayout();
        }
        bool wrapped=hitIndex==0&&MatchVisible();
        Press(PrevHit);UpdateLayout();
        Expect("md_find_across_rich_table_and_code",tested==3&&allVisible&&wrapped&&hitIndex==7&&
            ReferenceEquals(hits[7].box,folded)&&!folded.Folded&&MatchVisible());
        Press(PrevHit);UpdateLayout();
        var target=hits[hitIndex];
        double Y(IReadingUnit b,int index)=>b.View.TranslatePoint(b.GetRectFromCharacterIndex(index).TopLeft,Scroll).Y;
        double initial=Y(target.box,target.start),maxDelta=0;
        bool Stable(){
            var h=hits[hitIndex];
            maxDelta=Math.Max(maxDelta,Math.Abs(initial-Y(h.box,h.start)));
            return MatchVisible()&&h.box.Source==target.box.Source&&h.start==target.start&&
                h.box.View.FontSize==prefs.FontSize&&h.box is RichReadingBox b&&
                InlineElements<Run>(b).Single().FontSize==prefs.FontSize-1&&maxDelta<3;
        }
        bool anchored=true;
        foreach(int size in Enumerable.Range(13,9)){
            ChangeFont(size);
            anchored&=Stable();
        }
        ShowPage(new Reply{Rows=[ExampleTurn(520,"assistant","## 更早的命中\n"+paragraph)]},true);
        anchored&=hitIndex==7&&hits.Count==9&&Stable()&&!bodyBoxes.Single(b=>b.Source==folded.Source).Folded;
        ChangeFont(15);anchored&=Stable();
        CloseFind();UpdateLayout();
        var longBox=bodyBoxes.First(b=>b.Source.Key==target.box.Source.Key);
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset+Y(longBox,0)+105);
        UpdateLayout();
        var anchor=ReadingAnchor()!;
        bool character=anchor.Source==longBox.Source&&anchor.Index>0;
        ChangeFont(19);
        maxDelta=Math.Max(maxDelta,Math.Abs(Y(longBox,anchor.Index)-anchor.Y));
        anchor=ReadingAnchor()!;
        ShowPage(new Reply{Rows=[ExampleTurn(519,"assistant","- **更早一条**\n\nA | B\n- | -\n1 | 2")]},true);
        maxDelta=Math.Max(maxDelta,Math.Abs(Y(bodyBoxes.Single(b=>b.Source==anchor.Source),anchor.Index)-anchor.Y));
        checks["md_anchor_max_delta_px"]=Math.Round(maxDelta,3);
        Expect("md_zoom_and_prepend_rich_anchor",anchored&&character&&maxDelta<3);
        ChangeFont(15);
        var tableBox=bodyBoxes.OfType<RichReadingBox>().Last(b=>b.Table!=null);
        var wheel=new MouseWheelEventArgs(Mouse.PrimaryDevice,Environment.TickCount,-120){RoutedEvent=Mouse.PreviewMouseWheelEvent};
        double offset=Scroll.VerticalOffset;
        tableBox.RaiseEvent(wheel);UpdateLayout();
        Expect("md_rich_wheel_forwarding",wheel.Handled&&Math.Abs(Scroll.VerticalOffset-offset-120*.76)<1.5);
    }
    async Task CheckRichLayout()
    {
        phase="rich_layout";
        const string wrap="测试多行折行始终对齐正文起点，窗口缩小后仍能完整阅读所有内容。";
        var rich=RichSample("**"+wrap+wrap+"**\n[结构说明](docs/a.md) ｜ [实验台](tools/b.html)\n"+
            "- 父项\n  - 子项\n    - [x] "+wrap+wrap+"\n"+
            "检查项 | 输入 | 耗时 | 说明 | 最后一列\n:---|:---:|---:|---|---:\n"+
            "首帧 | `a | b` | 82 ms | **完成** | [最右侧目标](docs/a.md)");
        var table=rich.Last().Table!;
        var grid=(Grid)table.Content;
        var card=(Border)table.Parent;
        var wide=rich.TakeWhile(b=>b.Table==null).Cast<FrameworkElement>().Append(card).ToArray();
        int layouts=0;
        foreach(var (width,height) in new[]{(1220,830),(940,630),(740,530)}){
            Width=width;Height=height;collapsed=false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            LayoutWindow();UpdateLayout();
            bool chrome=FitsWithin(Workspace,Heading,Pin,Find,Follow,Latest,More,Scroll,Draft,ClearDraft,Check,Status,Jump)&&
                new FrameworkElement[]{Heading,Find,More,Draft,Check}.All(c=>c.IsVisible&&c.ActualWidth>20);
            bool body=FitsWithin(Messages,wide)&&wide.All(c=>{
                var p=c.TranslatePoint(new Point(),Scroll);
                return p.X>=-1&&p.X+c.ActualWidth<=Scroll.ViewportWidth+1&&
                    (c is not RichReadingBox b||LayoutInformation.GetLayoutClip(b.Host)?.Bounds.Contains(new Rect(b.RenderSize))==true);
            });
            bool cells=FitsWithin(grid,grid.Children.Cast<Border>().ToArray())&&rich.Where(b=>b.Table!=null).All(b=>
                b.ActualWidth>80&&b.ActualHeight<60&&b.GetRectFromCharacterIndex(0).Height>5);
            var item=rich.First(b=>b.SearchText==wrap+wrap&&b.Table==null&&b!=rich[0]);
            var first=item.GetRectFromCharacterIndex(0);
            var nextLine=item.GetRectFromCharacterIndex(item.SearchText.Length-1);
            bool hanging=nextLine.Top>first.Top&&Math.Abs(first.X-item.GetRectFromCharacterIndex(
                Enumerable.Range(1,item.SearchText.Length-1).First(j=>item.GetRectFromCharacterIndex(j).Top>first.Top)).X)<1;
            bool accessible=table.HorizontalScrollBarVisibility==ScrollBarVisibility.Auto&&table.ViewportWidth>200&&
                (width==1220||table.ScrollableWidth>0&&Descendants<ScrollBar>(table).Any(b=>b.Orientation==Orientation.Horizontal&&
                    b.IsVisible&&b.ActualWidth>200&&Descendants<Thumb>(b).Any(t=>t.ActualWidth>20&&t.ActualHeight>=6)));
            if(!chrome||!body||!cells||!hanging||!accessible){
                checks["md_layout_error"]=new{width,chrome,body,cells,hanging,accessible,table.ScrollableWidth,table.ViewportWidth,
                    messages=Messages.RenderSize.ToString(),scroll=Scroll.ViewportWidth,
                    units=wide.Select(c=>new {p=c.TranslatePoint(new Point(),Messages).ToString(),s=c.RenderSize.ToString(),
                        x=c.TranslatePoint(new Point(),Scroll).X,clip=LayoutInformation.GetLayoutClip(c)?.Bounds.ToString()})};
                throw new InvalidOperationException();
            }
            Press(Find);Query.Text="最右侧目标";UpdateLayout();
            var right=hits.Single();
            var rect=right.box.HitRects().Single();
            var p=right.box.View.TranslatePoint(rect.TopLeft,table);
            bool found=p.X>=0&&p.X+rect.Width<=table.ViewportWidth+1;
            Press(CloseFindButton);
            table.ScrollToLeftEnd();UpdateLayout();
            Expect("md_table_scroll_to_hit",found&&table.HorizontalOffset<1);
            layouts++;
        }
        checks["md_layouts"]=layouts;
        Expect("md_narrow_table_and_rich_no_clip",layouts==3);
        // Read the far side manually, then force a full reconstruction.
        var rows=turns.ToList();
        rows.Add(ExampleTurn(523,"assistant",string.Join("\n",Enumerable.Repeat(wrap,10))));
        ShowPage(new Reply{Rows=rows},false);
        table.ScrollToRightEnd();UpdateLayout();
        double x=table.HorizontalOffset;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset+table.TranslatePoint(new Point(),Scroll).Y);
        UpdateLayout();
        var anchor=ReadingAnchor()!;
        ShowPage(new Reply{Rows=[ExampleTurn(500,"user","插入一条更早消息")]},true);
        var restored=(RichReadingBox)bodyBoxes.Single(b=>b.Source==anchor.Source);
        double y=restored.TranslatePoint(restored.GetRectFromCharacterIndex(anchor.Index).TopLeft,Scroll).Y;
        Expect("md_manual_table_anchor",x>0&&anchor.TableOffset==x&&restored.Table!=null&&
            Math.Abs(restored.Table.HorizontalOffset-x)<1&&Math.Abs(y-anchor.Y)<3);
        Width=1220;Height=830;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        LayoutWindow();UpdateLayout();
    }
    async Task CheckReminders()
    {
        phase="reminders";
        bool Quiet()=>!flashing&&fakeFlashFlags==FLASHW_STOP&&Title==BaseTitle;
        void ClickMenu(){
            ReplyReminder.IsChecked=!ReplyReminder.IsChecked;
            ReplyReminder.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,ReplyReminder));
        }
        fakeForeground=false;
        int starts=fakeFlashStarts;
        fakeDelivery="replied";
        await InspectSession(all[2]);
        await InspectSession(all[0]); // Reopen a previously seen session, too.
        Expect("notify_history_replied_no_false_alarm",Quiet()&&fakeFlashStarts==starts&&ReplyReminder.IsChecked);
        fakeDelivery="responding";await Page(false,poll:true);
        attempts[SampleId]=MockAttempt;
        fakeDelivery="replied";fakeReceipt=OtherAttempt;await Page(false,poll:true);
        Expect("notify_wrong_attempt_silent",Quiet()&&fakeFlashStarts==starts&&blocked.Contains(SampleId));
        fakeReceipt=MockAttempt;await Page(false,poll:true);await Page(false,poll:true);
        bool started=flashing&&fakeFlashStarts==starts+1&&fakeFlashFlags==(FLASHW_TRAY|FLASHW_TIMERNOFG)&&
            Title=="● 新回复 · "+BaseTitle&&!Title.Contains(chosen!.Title)&&!Title.Contains(chosen.Id)&&!Title.Contains(chosen.Project);
        fakeForeground=true;OnActivated(EventArgs.Empty);
        Expect("notify_background_on_reply",started&&Quiet()&&BaseTitle==HostName+" · Claude 会话 "+typeof(MainWindow).Assembly.GetName().Version!.ToString(2));
        Follow.IsChecked=true;starts=fakeFlashStarts;
        async Task AppendAndReply(int key){
            fakeDelivery="received";await Page(false,poll:true);
            fakeRows=[..turns,ExampleTurn(key,"assistant","演示追加")];
            fakeDelivery="replied";await Page(false,poll:true);
        }
        await AppendAndReply(61);
        Expect("notify_foreground_silent",Quiet()&&fakeFlashStarts==starts&&shown==5);
        fakeForeground=false;ClickMenu();
        await AppendAndReply(62);
        Expect("notify_disabled_silent",!prefs.NotifyOnReply&&Quiet()&&fakeFlashStarts==starts&&shown==6&&ToastText.Text.Contains("关闭"));
        ClickMenu();
        fakeRows=[..turns,ExampleTurn(63,"user","追加本人正文")];
        await Page(false,poll:true);
        bool userSilent=Quiet();
        fakeRows=[..turns,ExampleTurn(64,"assistant","测试新增回复")];
        await Page(false,poll:true);await Page(false,poll:true);
        Expect("notify_follow_assistant_only",userSilent&&flashing&&fakeFlashStarts==starts+1&&Title=="● 新回复 · "+BaseTitle);
        Press(Latest);
        Expect("notify_latest_clears",Quiet());
        await AppendAndReply(65);
        Expect("notify_coalesced",flashing&&fakeFlashStarts==starts+2);
        fakeRows=null;fakeDelivery="none";fakeReceipt="";
        await InspectSession(all[1]);
        Expect("notify_switch_clears",Quiet());
        fakeList=Examples();fakeList[1]=fakeList[1] with{State="waiting"};
        Follow.IsChecked=true;
        await LoadList();
        Expect("notify_follow_busy_to_waiting",flashing&&Title=="● 待确认 · "+BaseTitle&&fakeFlashStarts==starts+3);
        ClickMenu();
        Expect("notify_disable_clears",Quiet());
        ClickMenu();
        fakeList=null;await LoadList();
        fakeList=Examples();fakeList[1]=fakeList[1] with{State="idle"};
        await LoadList();
        Expect("notify_follow_busy_to_idle",flashing&&Title=="● 新回复 · "+BaseTitle&&fakeFlashStarts==starts+4);
        fakeForeground=true;fakeList=null;
        await LoadList();await InspectSession(all[0]);
    }
    async Task CheckSync()
    {
        phase="sync";
        fakeTick=100_000;
        async Task Recent(int seconds){
            fakeList=Examples();
            fakeList[0]=fakeList[0] with{BlockedReason="recent",Ready=false,WaitSeconds=seconds};
            await LoadList();
        }
        await Recent(2);
        fakeList=null;
        int start=simulatedCalls.Count;
        fakeTick+=1999;await SyncTick();
        fakeTick++;modal=true;await SyncTick();modal=false;
        busy=true;await SyncTick();busy=false;
        Expect("cooldown_guards",start==simulatedCalls.Count&&!chosen!.Ready);
        await SyncTick();await SyncTick();
        Expect("cooldown_zero_auto_refresh_once",simulatedCalls.Skip(start).SequenceEqual(["list"])&&
            chosen!.Ready&&Check.IsEnabled&&CanControl(chosen)&&window==null);
        await Recent(1);
        fakeList![0]=fakeList[0] with{WaitSeconds=0};
        start=simulatedCalls.Count;
        for(int i=0;i<25;i++){fakeTick+=1000;await SyncTick();}
        Expect("cooldown_zero_no_storm",simulatedCalls.Skip(start).SequenceEqual(["list"])&&
            chosen is {Ready:false,WaitSeconds:0}&&window==null);
        await Recent(1);
        fakeOffline=true;start=simulatedCalls.Count;
        for(int i=0;i<20;i++){fakeTick+=1000;await SyncTick();}
        Expect("cooldown_disconnect_stops",!connected&&simulatedCalls.Skip(start).SequenceEqual(["list"]));
        fakeOffline=false;fakeList=null;
        await Run("recover",()=>Refresh());
        async Task<bool> Poll(int age,params string[] expected){
            fakeTick=lastListTick+age;
            nextSync=NowTick;
            int n=simulatedCalls.Count;
            await SyncTick();
            return simulatedCalls.Skip(n).SequenceEqual(expected);
        }
        foreach(int index in new[]{0,4,1,3}){
            await InspectSession(all[index]);
            Follow.IsChecked=true;
            int period=index is 0 or 4?60000:15000;
            Expect("follow_intervals",await Poll(period-1,"read")&&await Poll(period,"read","list"));
        }
        await InspectSession(all[0]);Follow.IsChecked=true;
        fakeRows=[..turns,ExampleTurn(71,"assistant","新正文")];
        Expect("follow_append_fast_list",await Poll(15000,"read","list")&&shown==5);
        fakeRows=[..turns,ExampleTurn(72,"user","新正文")];
        Expect("follow_append_deferred_list",await Poll(10000,"read")&&await Poll(20000,"read","list"));
        fakeRows=null;fakeTick=null;
        await LoadList();await InspectSession(all[0]);
    }
    async Task CheckDisconnects()
    {
        phase="diagnostics";
        using var testConnection=new Connection(ActiveHost);
        async Task<string> Diagnose(string input){
            using var stream=new MemoryStream(System.Text.Encoding.ASCII.GetBytes(input));
            return await Connection.ReadDiagnostic(stream);
        }
        foreach(var (token,code) in new[]{("timed out","timeout"),("Permission denied","auth"),("Host key verification failed","host_key"),("python.exe is not recognized","python_missing"),
            ("Could not resolve","unreachable"),("Connection refused","unreachable"),("No route","unreachable"),
            ("Network is unreachable","unreachable"),("other","connection")})
            Expect("ssh_fixed_category",await Diagnose("private-test "+token.ToUpperInvariant())==code);
        Expect("ssh_diagnostic_bounded",await Diagnose(new string('x',2048)+"Permission denied")=="connection"&&
            await Diagnose("timed out"+new string('x',65536))=="timeout"&&
            await testConnection.FailureCode(new TimeoutException())=="timeout"&&
            await testConnection.FailureCode(new System.ComponentModel.Win32Exception(2))=="ssh_missing");
        foreach(var (code,hint) in new[]{("ssh_missing","未找到 OpenSSH"),("timeout",$"连接 {HostName} 超时"),("auth","密钥核验未通过"),
            ("unreachable","暂时连不上"),("connection","连接中断"),("host",$"目标不是 {HostName}")}){
            string local=LocalText();
            var original=turns.ToList();
            window=SimulatedWindow();Follow.IsChecked=true;Toggle();
            fakeError=code;
            int n=simulatedCalls.Count;
            await Run("poll",()=>Page(false,poll:true));
            Expect("disconnect_diagnostics_safe",!connected&&!pageOk&&window==null&&Follow.IsChecked==false&&
                local.Length>0&&LocalText()==local&&turns.SequenceEqual(original)&&original.Count>0&&
                !Stage.IsEnabled&&!SelectRemote.IsEnabled&&!Undo.IsEnabled&&!SubmitOriginal.IsEnabled&&!Refocus.IsEnabled&&!Check.IsEnabled&&
                AlertBar.IsVisible&&Recover.IsEnabled&&Recover.Content as string=="重新连接"&&Status.Text.Contains(hint)&&
                AlertText.Text==networkFailure&&networkFailure.Length>0&&!networkFailure.Contains("private-test")&&
                !networkFailure.Contains("Exception")&&simulatedCalls.Skip(n).SequenceEqual(["read"]));
            fakeError=null;
            Press(Recover);
            Expect("diagnostic_recovery",connected&&pageOk&&networkFailure==""&&LocalText()==local&&window==null);
        }
    }
    async Task CheckModelPicker()
    {
        phase="models";
        var current=chosen!;
        var target=availableModels[1];
        MenuItem[] Rows()=>BuildModelMenu().Items.OfType<MenuItem>().ToArray();
        var rows=Rows();
        Expect("model_heading",current.ModelSummary=="Opus 5.6 (High)"&&Sub.Text.Contains(current.ModelSummary)&&
            Sub.ToolTip.ToString()!.Contains(current.Model)&&ModelCaption.Text.Contains(current.DisplayModel));
        OverviewTab.IsChecked=true;
        SetInspector(true);
        UpdateWorkspaceLinks();
        Expect("model_overview",Descendants<TextBlock>(OverviewRows).Any(t=>t.Text=="模型："+current.ModelSummary));
        SetInspector(false);
        Expect("model_unchecked",ModelPicker.IsEnabled&&rows.Count(i=>i.Tag is ModelOption)==2&&
            window==null&&CanPickModelDirect&&rows[0].IsChecked&&!rows[0].IsEnabled&&rows[1].IsEnabled&&
            rows.Any(i=>Equals(i.Header,ModelHint(current))&&!i.IsEnabled&&ModelHint(current).Contains("自动核对")));
        Draft.Text="本机草稿\r\n保留原文";
        string directDraft=Draft.Text;
        int beforePick=simulatedCalls.Count;
        decisions.Enqueue("cancel");
        await SwitchModelAsync(target);
        bool cancelled=simulatedCalls.Skip(beforePick).SequenceEqual(["list","read","check"])&&
            decisions.Count==0&&CanSwitchModel&&chosen?.Model==current.Model&&Draft.Text==directDraft;
        window=null;
        beforePick=simulatedCalls.Count;
        decisions.Enqueue("set_model");
        await SwitchModelAsync(target);
        Expect("model_direct_autocheck",cancelled&&simulatedCalls.Skip(beforePick).SequenceEqual(
            ["list","read","check","set_model","list"])&&chosen?.Model==target.Id&&Draft.Text==directDraft&&window==null);
        demoSelections.Clear();
        await LoadList();
        window=SimulatedWindow();
        window.Logon=true;
        window.Composer=false;
        Toggle();
        Expect("model_lockscreen_hint",RemoteInfo.Text.Contains("已锁屏")&&ModelHint(chosen!).Contains("已锁屏")&&
            !CanPickModelDirect&&!Rows()[1].IsEnabled&&Error("offscreen").Contains("托盘")&&Error("desktop_launch").Contains("未锁屏"));
        window=null;
        Draft.Text="";
        Toggle();
        rows=Rows();
        rows.Single(i=>Equals(i.Header,"立即核对原窗口")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        rows=Rows();
        Expect("model_ready",CanSwitchModel&&window!.ModelButton.Contains(current.DisplayModel)&&
            !rows[0].IsEnabled&&rows[1].IsEnabled&&!rows[1].IsChecked);
        var saved=availableModels;
        availableModels=[target with{Section="overflow"},..Enumerable.Range(1,8).Select(i=>new ModelOption($"demo-{i}",$"Demo {i}"))];
        rows=Rows();
        Expect("model_absent_and_overflow",rows[0].IsChecked&&!rows[0].IsEnabled&&Equals(rows[0].Header,current.DisplayModel)&&
            rows.Single(i=>Equals(i.Header,"更多模型")).Items[0] is MenuItem {IsEnabled:true,IsChecked:false});
        availableModels=saved;
        Draft.Text="  草稿第一行\r\n第二行  ";
        string original=Draft.Text;
        int start=simulatedCalls.Count;
        decisions.Enqueue("cancel");
        await SwitchModelAsync(target);
        Expect("model_cancel",simulatedCalls.Count==start&&CanSwitchModel&&Draft.Text==original);
        staged[current.Id]=Example;
        await SwitchModelAsync(target);
        bool blockedStaged=!CanSwitchModel&&!Rows()[1].IsEnabled;
        staged.Clear();
        window!.Blank=false;
        await SwitchModelAsync(target);
        bool blockedText=!CanSwitchModel&&!Rows()[1].IsEnabled;
        window.Blank=true;window.ModelCallable=false;
        await SwitchModelAsync(target);
        Expect("model_occupied",blockedStaged&&blockedText&&!Rows()[1].IsEnabled&&simulatedCalls.Count==start);
        window.ModelCallable=true;
        foreach(string code in new[]{"model_not_found","model_unverified","invalid_model","model_ambiguous","model_unavailable"}){
            fakeError=code;
            decisions.Enqueue("set_model");
            await SwitchModelAsync(target);
            Expect("model_error_"+code,window==null&&alert==Error(code)&&alert.Contains("模型")&&Draft.Text==original);
            fakeError=null;
            Press(Check);
        }
        start=simulatedCalls.Count;
        decisions.Enqueue("set_model");
        Follow.IsChecked=true;
        await SwitchModelAsync(target);
        Expect("model_switch_confirmed",simulatedCalls.Skip(start).SequenceEqual(["set_model","list"])&&
            chosen!.Model==target.Id&&ModelCaption.Text.Contains(target.Label)&&Sub.Text.Contains(target.Label)&&
            Draft.Text==original&&window==null&&!CanSwitchModel&&Follow.IsChecked==false&&ToastText.Text.Contains(target.Label));
        Press(Check);
        demoSelections.Clear();
        await LoadList();
        Expect("model_external_change_invalidates",window==null&&chosen!.Model==current.Model&&Draft.Text==original);
        Press(Check);
        delayedList=new(TaskCreationOptions.RunContinuationsAsynchronously);
        decisions.Enqueue("set_model");
        var pending=SwitchModelAsync(target);
        bool locked=busy&&locking&&window==null&&!ModelPicker.IsEnabled;
        var stale=delayedList;
        delayedList=null;
        demoSelections.Clear();
        stale.SetResult(await FakeRequest(new{action="list"}));
        await pending;
        Expect("model_stale_list",locked&&alert==Error("model_unverified")&&chosen!.Model==current.Model&&
            window==null&&Draft.Text==original);
        ShowAlert("");
        Draft.Text="";
        var prompt=new ActionDialog("set_model",current,target.Label);
        Expect("model_dialog",prompt.Prompt.Text=="切换远端会话模型"&&Equals(prompt.Yes.Content,"确认切换模型")&&
            prompt.No.IsDefault&&prompt.No.IsCancel&&prompt.Description.Text.Contains("不会发送消息"));
        prompt.Close();
    }

    async Task CheckDraftFlow()
    {
        phase="composer";
        await InspectSession(all[1]);
        int initial=simulatedCalls.Count;
        Press(Check);
        Expect("busy_is_read_only",!Stage.IsEnabled&&!SubmitOriginal.IsEnabled&&!simulatedCalls.Skip(initial).Contains("check"));
        await InspectSession(all[0]);
        Press(Check);
        Expect("stage_ready",Stage.IsEnabled&&!Undo.IsEnabled&&!SubmitOriginal.IsEnabled);
        bool hidden=TrimDraft.Visibility==Visibility.Collapsed&&!TrimDraft.IsEnabled;
        const string spaced="  测试内容\n";
        Draft.Text=spaced;
        bool available=TrimDraft.IsVisible&&TrimDraft.IsEnabled&&LocalText()==spaced&&!Stage.IsEnabled&&!SubmitOriginal.IsEnabled;
        locking=true;Toggle();
        Expect("trim_locked",!TrimDraft.IsEnabled&&!TrimDraft.IsVisible&&LocalText()==spaced);
        locking=false;Toggle();Press(TrimDraft);
        bool trimmed=LocalText()=="测试内容"&&!TrimDraft.IsVisible&&Stage.IsEnabled&&Draft.CanUndo&&
            ToastText.Text=="已去除首尾空白，Ctrl+Z 可撤销";
        Draft.Undo();
        Expect("trim_button_only_when_needed",hidden&&available&&trimmed&&LocalText()==spaced&&TrimDraft.IsVisible&&
            !Stage.IsEnabled&&!SubmitOriginal.IsEnabled);
        foreach(var input in new[]{" a","a\n","#command","/cmd","!powershell",new string('x',12001)}){
            Draft.Text=input;
            Expect("reject_bad_text",!Stage.IsEnabled&&!SubmitOriginal.IsEnabled);
        }
        Draft.Text=Example;decisions.Enqueue("no");Press(Stage);
        Expect("stage_cancelled",fakeDraft==""&&!simulatedCalls.Contains("draft"));
        decisions.Enqueue("draft");Press(Stage);
        Expect("staged_single_action",fakeDraft==Example&&!Stage.IsEnabled&&Undo.IsEnabled&&SubmitOriginal.IsEnabled);
        fakeDraft="";Press(Check);
        Expect("stale_blank_blocks_restage",!Stage.IsEnabled&&!SubmitOriginal.IsEnabled&&Restore.IsEnabled);
        int preDetach=simulatedCalls.Count;
        decisions.Enqueue("detach");Press(Restore);
        Expect("detach_only_local",simulatedCalls.Count==preDetach&&LocalText()==Example&&window==null&&!staged.ContainsKey(SampleId));
        Press(Check);decisions.Enqueue("draft");Press(Stage);
        Search.Text="not a listed target";
        Expect("hidden_target_blocks",!Listed&&window==null&&!SubmitOriginal.IsEnabled&&!Check.IsEnabled);
        ResetFiltersNow();Press(Check);
        Draft.Text+="X";
        Expect("edited_blocks",!SubmitOriginal.IsEnabled&&Undo.IsEnabled&&Restore.IsEnabled);
        Press(Restore);Expect("exact_restore",LocalText()==Example&&SubmitOriginal.IsEnabled);
        window!.Current=all[2].Id;Toggle();Expect("page_mismatch",!SubmitOriginal.IsEnabled);
        window=SimulatedWindow();window!.Version="other";Toggle();Expect("version_blocks",!SubmitOriginal.IsEnabled&&!Undo.IsEnabled);
        window=SimulatedWindow();window!.Callable=false;Toggle();Expect("no_invoke_blocks",!SubmitOriginal.IsEnabled);
        window=SimulatedWindow();Toggle();
        fakeDraft="other";
        decisions.Enqueue("clear");Press(Undo);
        Expect("no_clear_different",fakeDraft=="other"&&staged[SampleId]==Example);
        decisions.Enqueue("send");await Submit();
        Expect("no_submit_different",TestCommits==0&&fakeDraft=="other");
        decisions.Clear();
        fakeDraft=Example;Press(Check);decisions.Enqueue("clear");Press(Undo);
        Expect("undo_keeps_local",fakeDraft==""&&LocalText()==Example&&!SubmitOriginal.IsEnabled&&Stage.IsEnabled);
        fakeTarget=all[2].Id;Press(Check);
        Expect("switch_only_idle",SelectRemote.IsEnabled&&!Stage.IsEnabled);
        window!.Links=[SampleId,SampleId];Toggle();Expect("ambiguous_link_blocks",!SelectRemote.IsEnabled);
        Press(Check);decisions.Enqueue("select");Press(SelectRemote);
        Expect("switch_then_stage",fakeTarget==chosen!.Id&&Stage.IsEnabled);
        decisions.Enqueue("draft");Press(Stage);
        decisions.Enqueue("cancel");await Submit();
        Expect("cancel_preview_zero",TestCommits==0&&simulatedCalls.Last()=="cancel"&&staged.ContainsKey(SampleId));
        fakeCancelDisconnect=true;Follow.IsChecked=true;
        decisions.Enqueue("cancel");await Submit();
        Expect("cancel_disconnect_safe",!connected&&Follow.IsChecked==false&&TestCommits==0&&simulatedCalls.Last()=="cancel"&&
            window==null&&staged[SampleId]==Example&&LocalText()==Example&&AlertText.Text==Error("auth"));
        fakeCancelDisconnect=false;Press(Recover);Press(Check);
        decisions.Enqueue("edit");await Submit();
        Expect("change_in_dialog_zero",TestCommits==0&&!SubmitOriginal.IsEnabled&&simulatedCalls.Last()=="cancel");
        Press(Restore);
        fakeDelivery="replied";fakeReceipt=OtherAttempt;fakeTimeout=true;
        int beforeTimeout=simulatedCalls.Count;
        decisions.Enqueue("send");await Submit();
        Expect("commit_disconnect_pending_safe",!connected&&Follow.IsChecked==false&&window==null&&
            pendingTexts.GetValueOrDefault(SampleId)==Example&&blocked.Contains(SampleId)&&LocalText()==Example&&
            simulatedCalls.Skip(beforeTimeout).SequenceEqual(["prepare","commit"]));
        Press(Recover);
        Expect("reconnect_read_only",connected&&simulatedCalls.Skip(beforeTimeout+2).SequenceEqual(["list","read"]));
        Follow.IsChecked=true;
        Expect("old_receipt_never_acknowledges_timeout",TestCommits==1&&lastDelivery[SampleId]=="pending"&&blocked.Contains(SampleId)&&Follow.IsChecked==true);
        Expect("pending_text_reviewable",pendingTexts.GetValueOrDefault(SampleId)==Example&&ReviewPending.Visibility==Visibility.Visible&&ReviewPending.IsEnabled&&HasUnsaved);
        await Submit();await Page(false,poll:true);
        Expect("no_resend",TestCommits==1&&blocked.Contains(SampleId));
        fakeReceipt=MockAttempt;fakeDelivery="received";
        await Page(false,poll:true);
        Expect("matching_user_observed",lastDelivery[SampleId]=="received"&&blocked.Contains(SampleId)&&!pendingTexts.ContainsKey(SampleId)&&ReviewPending.Visibility==Visibility.Collapsed&&LocalText()=="");
        fakeDelivery="responding";await Page(false,poll:true);
        Expect("responding_blocked",lastDelivery[SampleId]=="responding"&&blocked.Contains(SampleId));
        fakeDelivery="replied";await Page(false,poll:true);
        Expect("matching_reply_only",lastDelivery[SampleId]=="replied"&&!blocked.Contains(SampleId)&&!attempts.ContainsKey(SampleId));
        fakeDraft="";fakeTimeout=false;
        window=SimulatedWindow();window.Logon=true;window.Blank=false;window.Enabled=true;Toggle();
        Expect("stale_focus_not_send",Refocus.IsEnabled&&!SubmitOriginal.IsEnabled&&!Stage.IsEnabled);
        fakeOffline=true;ChangeDraft("keep offline");int last=shown;
        await Run("refresh",()=>Refresh());
        Expect("disconnect_preserves",!connected&&window==null&&LocalText()=="keep offline"&&shown==last&&Follow.IsChecked==false);
        fakeOffline=false;
        await Run("reconnect",()=>Refresh());
        Expect("reconnect_keeps_draft",connected&&Listed&&LocalText()=="keep offline"&&window==null);
        Press(Check);fakeError="timeout";decisions.Enqueue("draft");
        int beforeFailure=simulatedCalls.Count;
        Press(Stage);
        Expect("stage_disconnect_unknown",!connected&&window==null&&stageUnknown.Contains(SampleId)&&staged[SampleId]==LocalText()&&
            simulatedCalls.Skip(beforeFailure).SequenceEqual(["draft"])&&!Stage.IsEnabled);
        fakeError=null;Press(Recover);Press(Check);
        Expect("stage_unknown_not_retried",stageUnknown.Contains(SampleId)&&!Stage.IsEnabled&&Restore.IsEnabled&&
            simulatedCalls.Skip(beforeFailure).Count(x=>x=="draft")==1);
        decisions.Enqueue("detach");Press(Restore);
        attempts[SampleId]=MockAttempt;retainedDrafts.Add(SampleId);pendingTexts[SampleId]=LocalText();
        ChangeDraft("重新连接后编辑的本机草稿");
        ShowDelivery(SampleId,"replied",MockAttempt);
        Expect("late_receipt_keeps_edited_draft",LocalText()=="重新连接后编辑的本机草稿"&&drafts[SampleId]==LocalText()&&
            !pendingTexts.ContainsKey(SampleId)&&!retainedDrafts.Contains(SampleId));
    }
    async Task CheckSendGate()
    {
        var flow=new SendOnce();
        int tries=0;
        Task<Reply> Transport(object request)
        {
            var action=(string)request.GetType().GetProperty("action")!.GetValue(request)!;
            if(action=="prepare")return Task.FromResult(new Reply{Current=SampleId,Ticket="ticket",Attempt=MockAttempt,Eligible=true});
            if(action=="commit")tries++;
            return Task.FromResult(new Reply{Delivery="pending"});
        }
        Task<Reply>? concurrent=null;
        var first=await flow.RunAsync(SampleId,Example,Transport,()=>true,_=>true,_=>{
            concurrent=flow.RunAsync(SampleId,Example,Transport,()=>true,_=>true,_=>throw new InvalidOperationException());
        });
        Expect("concurrency_one_only",first.Delivery=="pending"&&tries==1&&concurrent!=null&&(await concurrent).Error=="concurrent");
        var noAttempt=await flow.RunAsync(SampleId,Example,_=>Task.FromResult(new Reply{Current=SampleId,Ticket="t",Eligible=true}),
            ()=>true,_=>true,_=>throw new InvalidOperationException());
        Expect("missing_attempt_blocks",noAttempt.Error=="mismatch"&&tries==1);
    }
    async Task CheckDialogs()
    {
        phase="dialogs";
        var target=chosen!;
        var dialog=new ActionDialog("send",target,Example,Environment.TickCount64+30000){Opacity=0,ShowInTaskbar=false,ShowActivated=false};
        dialog.Owner=this;dialog.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Expect("confirm_identity_and_body",dialog.Preview.IsReadOnly&&dialog.Preview.Text==Example&&dialog.Identifier.Text==target.Id&&dialog.TargetTitle.Text==target.Title);
        Expect("taildesk_dialog_default_host",dialog.Title=="Claude TailDesk · 确认发送到原会话"&&
            dialog.Project.Text.StartsWith("Claude TailDesk · ",StringComparison.Ordinal));
        Expect("default_cancel",dialog.No.IsDefault&&dialog.No.IsCancel&&!dialog.Yes.IsDefault&&dialog.Description.Text.Contains("费用"));
        dialog.Close();
        var expired=new ActionDialog("send",target,Example,Environment.TickCount64-100);
        expired.Tick();Expect("confirm_expired",!expired.Yes.IsEnabled);expired.Close();
        var pending=new ActionDialog("pending",target,Example);
        Expect("pending_dialog_readonly",pending.Preview.IsReadOnly&&pending.Preview.Text==Example&&!pending.Yes.IsEnabled&&pending.Yes.Visibility==Visibility.Collapsed&&pending.No.IsDefault);
        pending.Close();
        var warning=new ActionDialog("close",null,"",0,2,1,3);
        Expect("warn_both_draft_types",warning.No.IsDefault&&warning.Description.Text.Contains("2 份")&&warning.Description.Text.Contains("1 个")&&warning.Description.Text.Contains("3 份待核实原文"));
        warning.Close();
    }
    void CheckPreferences()
    {
        phase="prefs";
        string temp=Path.Combine(Path.GetTempPath(),"Remote-test-"+Guid.NewGuid().ToString("N")+".json");
        try{
            var p=new ViewPreferences(temp);
            p.TogglePin(SampleId);p.SetFont(19);p.SetCollapsed(true);
            var reopened=new ViewPreferences(temp);
            var contents=File.ReadAllText(temp);
            Expect("privacy_preferences",reopened.IsPinned(SampleId)&&reopened.Collapsed&&reopened.FontSize==19&&
                !contents.Contains(SampleId)&&!contents.Contains(Example)&&!contents.Contains("draft",StringComparison.OrdinalIgnoreCase));
            File.WriteAllText(temp,"{\"Schema\":1,\"FontSize\":16,\"Collapsed\":true,\"Pins\":[]}");
            var legacy=new ViewPreferences(temp);
            bool compatible=!legacy.LoadFailed&&legacy.NotifyOnReply&&legacy.SetNotifyOnReply(false);
            var updated=new ViewPreferences(temp);
            contents=File.ReadAllText(temp);
            Expect("notify_pref_backward_compat",compatible&&!updated.LoadFailed&&!updated.NotifyOnReply&&
                updated.Collapsed&&updated.FontSize==16&&contents.Contains("\"Schema\":1")&&!contents.Contains(SampleId)&&
                !contents.Contains(Example)&&!contents.Contains(chosen!.Title)&&!contents.Contains(chosen.Project));
            File.WriteAllText(temp,"{");
            var bad=new ViewPreferences(temp);
            Expect("invalid_settings_safe",bad.LoadFailed&&bad.FontSize==15&&!bad.TogglePin(SampleId)&&!bad.SetNotifyOnReply(false)&&File.ReadAllText(temp)=="{");
            foreach(var invalid in new[]{("{\"Schema\":2,\"Pins\":[]}","newer_schema"),("{\"Schema\":1,\"Pins\":null}","null_pins"),(new string(' ',512001),"oversized")}){
                phase=invalid.Item2;
                File.WriteAllText(temp,invalid.Item1);
                var blockedPrefs=new ViewPreferences(temp);
                Expect(invalid.Item2,blockedPrefs.LoadFailed&&blockedPrefs.FontSize==15&&!blockedPrefs.Collapsed&&
                    !blockedPrefs.SetFont(16)&&!blockedPrefs.SetNotifyOnReply(false)&&File.ReadAllText(temp)==invalid.Item1);
            }
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    string NodeKey(string id)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ActiveHost!.Id+":"+id)));
    void CheckTreePreferences()
    {
        phase="tree_prefs_backward_compat_and_privacy";
        string file=Path.Combine(Path.GetTempPath(),"Remote-prefs-"+Guid.NewGuid().ToString("N")+".json");
        var data=TreeExamples();
        var first=data[0] with{Project=@"D:\private\project"};
        var second=data[1];
        try{
            File.WriteAllText(file,JsonSerializer.Serialize(new{Schema=1,FontSize=17,Collapsed=true,
                Pins=new[]{NodeKey(first.Id)},NotifyOnReply=false}));
            var p=new ViewPreferences(file,ActiveHost!.Id);
            bool legacy=!p.LoadFailed&&!p.GroupByProject&&!p.HideArchived&&p.NodeCollapsed(first.Id)==null&&
                p.IsPinned(first.Id)&&!p.NotifyOnReply&&p.FontSize==17&&p.Collapsed;
            bool saved=p.SetGroupByProject(true)&&p.SetHideArchived(true)&&p.SetNodeCollapsed(first.Id,false)&&
                p.SetNodeCollapsed(first.Id,true)&&p.SetNodeCollapsed(second.Id,true)&&p.SetNodeCollapsed(second.Id,false);
            var read=new ViewPreferences(file,ActiveHost!.Id);
            string raw=File.ReadAllText(file);
            using var json=JsonDocument.Parse(raw);
            var root=json.RootElement;
            bool Only(string field,Session s)=>root.GetProperty(field).EnumerateArray().Single().GetString()==NodeKey(s.Id);
            bool privacy=root.GetProperty("Schema").GetInt32()==1&&Only("Pins",first)&&Only("CollapsedNodes",first)&&
                Only("ExpandedNodes",second)&&!raw.Contains("private")&&!raw.Contains(Example)&&
                data.All(s=>!raw.Contains(s.Id)&&!raw.Contains(s.Title)&&!raw.Contains(s.Project));
            foreach(string broken in new[]{"{","{\"Schema\":2,\"Pins\":[]}","{\"Schema\":1,\"Pins\":null}",
                "{\"Schema\":1,\"Pins\":[]}".PadRight(512001)}){
                File.WriteAllText(file,broken);
                var bad=new ViewPreferences(file,ActiveHost!.Id);
                Expect(phase,bad.LoadFailed&&!bad.SetHideArchived(true)&&!bad.SetGroupByProject(true)&&
                    !bad.SetNodeCollapsed(first.Id,true)&&File.ReadAllText(file)==broken);
            }
            Expect(phase,legacy&&saved&&privacy&&!read.LoadFailed&&read.GroupByProject&&read.HideArchived&&
                read.NodeCollapsed(first.Id)==true&&read.NodeCollapsed(second.Id)==false&&read.IsPinned(first.Id)&&!read.NotifyOnReply);
        }finally{if(File.Exists(file))File.Delete(file);}
    }
    void CheckTreeModel()
    {
        var data=TreeExamples();
        var temp=new ViewPreferences();
        SessionTree Build(IEnumerable<Session> rows)=>new(rows,temp,"",false,false,_=>false);
        var chain=data.Take(4).Append(data[4] with{ParentId=data[3].Id}).ToList();
        var nested=Build(chain.AsEnumerable().Reverse());
        Expect("tree_three_levels_and_depth_cap",nested.Rows.SequenceEqual(chain)&&
            chain.Select(s=>s.Depth).SequenceEqual([0,1,2,3,4])&&chain.Select(s=>s.VisualDepth).SequenceEqual([0,1,2,3,3])&&
            chain.All(s=>s.IndentMargin.Left==14*s.VisualDepth&&s.GuideLevels.Count()==s.VisualDepth)&&chain[0].DescendantCount==4);
        int[] parents=[0,2,1,4,5,3,-1];
        var broken=parents.Select((parent,i)=>data[i] with{ParentId=parent<0?"orphan":data[parent].Id}).ToList();
        var forest=Build(broken);
        Expect("tree_cycle_and_orphan_safe",forest.Rows.Count==broken.Count&&forest.Rows.All(s=>s.Depth==0&&!s.HasChildren)&&
            forest.Rows.Distinct().Count()==broken.Count&&!ValidHierarchy(broken));
        var deep=Enumerable.Range(0,4096).Select(i=>data[0] with{Id=$"n{i}",ParentId=i==0?"":$"n{i-1}"}).ToList();
        var tall=Build(deep.AsEnumerable().Reverse());
        var ties=Build([data[2] with{ParentId="",Stamp=1},data[1] with{ParentId="",Stamp=1},data[1]]);
        Expect("tree_deep_chain_and_stable_ties",tall.Rows.Count==4096&&deep[^1].Depth==4095&&deep[^1].VisualDepth==3&&
            tall.Ancestors(deep[^1].Id).Count()==4095&&ties.Rows.Select(s=>s.Id).SequenceEqual([data[1].Id,data[2].Id]));

        var ranked=TreeExamples();
        ranked[2]=ranked[2] with{Stamp=ranked[8].Stamp+1};
        ranked[1]=ranked[1] with{Stamp=ranked[0].Stamp};
        var order=Build(ranked).Rows;
        Expect("tree_subtree_recency_sort_and_archive_bottom",order.SequenceEqual(new[]{0,1,2,3,4,7,8,9,10}.Select(i=>ranked[i]))&&
            ranked[7].Archived&&ranked[7].Stamp>ranked[2].Stamp&&Build(TreeExamples()).Rows[0].Id==ranked[8].Id);
        var before=ranked[2];
        int hash=before.GetHashCode(),changes=0;
        before.PropertyChanged+=(_,_)=>changes++;
        var other=before with{Title="不同标题",ParentId="",SpawnKind=""};
        Build([before]);
        var json=JsonSerializer.Serialize(before);
        Expect("tree_identity_and_json_stable",changes>0&&hash==before.GetHashCode()&&before.Equals(other)&&hash==other.GetHashCode()&&
            before.Depth==0&&json.Contains("\"ParentId\"")&&json.Contains("\"SpawnKind\"")&&
            !json.Contains("Depth")&&!json.Contains("TreeCollapsed")&&!json.Contains("Section")&&!json.Contains("IsContext"));
    }
    Session[] VisibleSessions()=>Sidebar.Items.Cast<Session>().ToArray();
    ListBoxItem TreeRow(Session s)
    {
        Sidebar.ScrollIntoView(s);
        Sidebar.UpdateLayout();
        return Descendants<ListBoxItem>(Sidebar).Single(row=>ReferenceEquals(row.DataContext,s));
    }
    Button TreeButtonFor(Session s)=>Descendants<Button>(TreeRow(s)).Single(b=>b.Name=="TreeToggle");
    static void ClickSetting(MenuItem menu)
    {
        if(!menu.IsEnabled)throw new InvalidOperationException();
        menu.IsChecked=!menu.IsChecked;
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,menu));
    }
    bool Paused()=>!Listed&&window==null&&AlertBar.IsVisible&&AlertText.Text.Contains("暂停")&&
        Recover.Content as string=="显示当前会话"&&Recover.IsEnabled&&
        new[]{Check,SelectRemote,Stage,Undo,SubmitOriginal,Restore,Refocus}.All(b=>!b.IsEnabled);
    async Task CheckSessionTree()
    {
        CheckTreeModel();
        CheckTreePreferences();
        phase="tree_fixture";
        Home();drafts.Clear();staged.Clear();
        fakeDraft="";fakeDelivery="none";fakeReceipt="";
        fakeList=TreeExamples();
        Width=1220;Height=830;collapsed=false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        LayoutWindow();
        await Run("tree",()=>Refresh());
        var root=all[0];var busyChild=all[1];var target=all[2];var branch=all[4];var archived=all[7];
        var visible=VisibleSessions();
        var button=TreeButtonFor(branch);
        var badge=Descendants<Border>(button).Single(b=>b.Name=="TreeBadge");
        Expect("tree_archive_only_branch_default_collapsed",branch.TreeCollapsed&&branch.DescendantCount==2&&
            branch.HasChildren&&badge.IsVisible&&((TextBlock)badge.Child).Text=="2"&&button.ToolTip as string=="展开 2 个子会话"&&
            !visible.Contains(all[5])&&!visible.Contains(all[6])&&visible.Contains(archived)&&
            !root.TreeCollapsed&&!busyChild.TreeCollapsed&&root.DescendantCount==7&&visible.Length==9);
        LiveOnly.IsChecked=true;
        var cards=Shortlist.Children.OfType<Button>().Select(System.Windows.Automation.AutomationProperties.GetName);
        Expect("tree_home_skips_context",cards.SequenceEqual(VisibleSessions().Where(s=>!s.IsContext).Take(3).Select(s=>s.Title))&&
            Shortlist.Children.Count==3&&root.IsContext&&Count.Text=="会话   3"&&AllTab.Content as string=="全部 11");
        AllTab.IsChecked=true;
        await InspectSession(target);
        ChangeDraft(Example);
        int start=simulatedCalls.Count;
        var press=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left){
            RoutedEvent=UIElement.PreviewMouseLeftButtonDownEvent};
        TreeButtonFor(branch).RaiseEvent(press);
        bool expanded=press.Handled&&Listed&&chosen==target&&ReferenceEquals(Sidebar.SelectedItem,target)&&
            !branch.TreeCollapsed&&VisibleSessions().Contains(all[5])&&TreeButtonFor(branch).ToolTip as string=="收起 2 个子会话"&&
            new ViewPreferences(testPreferences,ActiveHost!.Id).NodeCollapsed(branch.Id)==false;
        var click=new RoutedEventArgs(Button.ClickEvent);
        TreeButtonFor(branch).RaiseEvent(click);
        var raw=File.ReadAllText(testPreferences!);
        Expect("tree_toggle_expand_no_selection_change",expanded&&click.Handled&&branch.TreeCollapsed&&!VisibleSessions().Contains(all[5])&&
            Listed&&chosen==target&&ReferenceEquals(Sidebar.SelectedItem,target)&&simulatedCalls.Count==start&&
            new ViewPreferences(testPreferences,ActiveHost!.Id).NodeCollapsed(branch.Id)==true&&raw.Contains(NodeKey(branch.Id))&&!raw.Contains(branch.Id));

        fakeTarget=target.Id;
        Press(Check);
        bool armed=window!=null&&Stage.IsEnabled&&Listed;
        start=simulatedCalls.Count;
        Press(TreeButtonFor(root));
        bool stopped=Paused()&&chosen==target&&root.TreeCollapsed&&!Sidebar.Items.Contains(target)&&LocalText()==Example;
        Press(Recover);
        Expect("tree_collapse_hides_chosen_blocks_writes",armed&&stopped&&Listed&&chosen==target&&!root.TreeCollapsed&&
            !busyChild.TreeCollapsed&&window==null&&!Stage.IsEnabled&&LocalText()==Example&&AlertBar.Visibility==Visibility.Collapsed&&
            simulatedCalls.Count==start&&new ViewPreferences(testPreferences,ActiveHost!.Id).NodeCollapsed(root.Id)==false);
        Press(TreeButtonFor(root));
        string original=File.ReadAllText(testPreferences!);
        LiveOnly.IsChecked=true;
        bool online=Listed&&root.IsContext&&!root.TreeCollapsed&&busyChild.Depth==1&&target.Depth==2&&
            Count.Text=="会话   3"&&LiveOnly.Content as string=="在线 3"&&VisibleSessions().Count(s=>!s.IsContext)==3;
        Sidebar.SelectedItem=root;
        bool context=chosen==root&&Paused()&&shown>0;
        AllTab.IsChecked=true;
        Search.Text="首帧 render";
        bool search=VisibleSessions().SequenceEqual([root,busyChild,target])&&root.IsContext&&busyChild.IsContext&&
            !target.IsContext&&target.Depth==2&&Count.Text=="搜索结果   1"&&AllTab.Content as string=="全部 1"&&
            LiveOnly.Content as string=="在线 1"&&DraftsOnly.Content as string=="草稿 1"&&Paused();
        Press(TreeButtonFor(root));
        bool forced=!root.TreeCollapsed&&Sidebar.Items.Contains(target);
        Search.Clear();
        Expect("tree_filter_keeps_ancestor_context",online&&context&&search&&forced&&root.TreeCollapsed&&Listed&&
            !root.IsContext&&!Sidebar.Items.Contains(target)&&File.ReadAllText(testPreferences!)==original&&
            simulatedCalls.Skip(start).SequenceEqual(["read"]));
        Press(TreeButtonFor(root));
        await InspectSession(target);
        Press(Check);
        bool ready=window!=null&&Stage.IsEnabled;
        start=simulatedCalls.Count;
        Search.Text="内存峰值";
        bool weak=target.IsContext&&chosen==target&&Paused()&&Sidebar.Items.Contains(target);
        Press(Recover);
        Expect("tree_context_revokes_checked_window",ready&&weak&&Listed&&window==null&&chosen==target&&LocalText()==Example&&
            Search.Text==""&&AllTab.IsChecked==true&&simulatedCalls.Count==start);

        await InspectSession(root);
        var normal=VisibleSessions();
        var subtree=normal.Where(s=>s==root||s.Depth>0).ToArray();
        start=simulatedCalls.Count;
        Press(Pin);
        var pinned=VisibleSessions();
        bool moved=normal[0]!=root&&pinned.Take(subtree.Length).SequenceEqual(subtree)&&
            subtree.All(s=>s.SectionName=="已置顶")&&pinned.Skip(subtree.Length).All(s=>s.SectionName=="会话")&&
            pinned.Distinct().Count()==normal.Length&&Sidebar.Items.Groups?.Count==2;
        Press(Pin);
        Expect("tree_pin_root_moves_subtree",moved&&VisibleSessions().SequenceEqual(normal)&&!root.Pinned&&Listed&&
            simulatedCalls.Count==start);
        await InspectSession(busyChild);
        start=simulatedCalls.Count;
        Press(Pin);
        var top=VisibleSessions();
        bool lifted=top.Take(3).SequenceEqual([busyChild,target,all[3]])&&top.Take(3).All(s=>s.SectionName=="已置顶")&&
            busyChild.Depth==0&&busyChild.ParentHint.Contains(root.Title)&&target.Depth==1&&root.SectionName=="会话"&&
            top.Distinct().Count()==normal.Length&&top.Length==normal.Length&&Listed;
        Press(Pin);
        Expect("tree_pin_child_elevates_without_duplicate",lifted&&VisibleSessions().SequenceEqual(normal)&&
            busyChild.Depth==1&&busyChild.ParentHint==""&&target.Depth==2&&simulatedCalls.Count==start);
        start=simulatedCalls.Count;
        ClickSetting(GroupProjects);
        var grouped=VisibleSessions();
        bool projects=new ViewPreferences(testPreferences,ActiveHost!.Id).GroupByProject&&grouped.Select(s=>s.SectionName).Distinct()
            .SequenceEqual(["sdk-docs","desktop-client","build-tools"])&&grouped.Skip(1).Take(subtree.Length).SequenceEqual(subtree)&&
            root.Group!=target.Group&&subtree.All(s=>s.SectionName==root.Group)&&Sidebar.Items.Groups?.Count==3;
        ClickSetting(GroupProjects);
        Expect("tree_group_by_project_keeps_subtrees_intact",projects&&!prefs.GroupByProject&&VisibleSessions().SequenceEqual(normal)&&
            normal.All(s=>s.SectionName=="会话")&&simulatedCalls.Count==start);

        await InspectSession(archived);
        start=simulatedCalls.Count;
        ClickSetting(HideArchived);
        bool hidden=Paused()&&chosen==archived&&VisibleSessions().All(s=>!s.Archived)&&new ViewPreferences(testPreferences,ActiveHost!.Id).HideArchived;
        Press(Recover);
        Expect("tree_hide_archived_toggle_and_recover",hidden&&!HideArchived.IsChecked&&!new ViewPreferences(testPreferences,ActiveHost!.Id).HideArchived&&
            Listed&&chosen==archived&&VisibleSessions().Contains(archived)&&!CanControl(archived)&&simulatedCalls.Count==start);
        CheckTreeModes();
        await CheckTreeLayout();
        await CheckMissingTree();
    }
    void CheckTreeModes()
    {
        int start=simulatedCalls.Count,cases=0;
        var root=all[0];var child=all[1];
        staged[all[8].Id]="仅远端暂存的模拟草稿";
        foreach(bool pinRoot in new[]{false,true})
        foreach(bool pinChild in new[]{false,true})
        foreach(bool group in new[]{false,true})
        foreach(bool hide in new[]{false,true})
        foreach(string query in new[]{"","首帧"})
        foreach(var tab in new[]{AllTab,LiveOnly,DraftsOnly}){
            if(root.Pinned!=pinRoot)prefs.TogglePin(root.Id);
            if(child.Pinned!=pinChild)prefs.TogglePin(child.Id);
            if(group!=prefs.GroupByProject)prefs.SetGroupByProject(group);
            if(hide!=prefs.HideArchived)prefs.SetHideArchived(hide);
            filtering=true;
            Search.Text=query;tab.IsChecked=true;
            filtering=false;
            Refilter();
            var rows=VisibleSessions();
            var direct=all.Where(s=>(!hide||!s.Archived)&&s.Title.Contains(query)&&
                (tab!=LiveOnly||s.Online)&&(tab!=DraftsOnly||HasDraft(s))).ToList();
            Expect("tree_no_duplicate_ids_invariant",rows.Select(s=>s.Id).Distinct().Count()==rows.Length&&
                rows.Where(s=>!s.IsContext).All(direct.Contains)&&tree!.Matches==direct.Count&&
                (!tree.Filtering||direct.All(rows.Contains)));
            if(pinRoot&&pinChild)Expect("tree_nested_pins_stay_together",rows[0]==root&&child.Depth==1&&
                root.SectionName=="已置顶"&&child.SectionName==root.SectionName&&child.ParentHint=="");
            cases++;
        }
        checks["tree_view_cases"]=cases;
        Expect("tree_views_local_only",cases==96&&simulatedCalls.Count==start);
        staged.Clear();
        prefs.TogglePin(child.Id);prefs.SetGroupByProject(false);prefs.SetHideArchived(false);
        ResetFiltersNow();
    }
    async Task CheckMissingTree()
    {
        var target=all[2];
        staged.Clear();
        fakeList=[..all.Where(s=>s!=target)];
        await Run("missing",()=>Refresh());
        Expect("tree_missing_retains_draft",chosen is {State:"missing",Depth:2}&&chosen.Id==target.Id&&Listed&&
            !CanControl(chosen)&&LocalText()==Example&&VisibleSessions().Count(s=>s==target)==1);
        fakeList=TreeExamples();
        fakeList[1]=fakeList[1] with{Archived=true,State="history"};
        await Run("bridge",()=>Refresh());
        ClickSetting(HideArchived);
        bool activeChild=Listed&&!Sidebar.Items.Contains(all[1])&&all[1].Depth==1&&chosen!.Depth==2&&
            chosen.SectionName==all[0].SectionName;
        Search.Text="首帧";
        Expect("tree_archive_bridge",activeChild&&Listed&&all[1].IsContext&&Sidebar.Items.Contains(all[1])&&
            chosen!.Depth==2&&VisibleSessions().Count(s=>!s.IsContext)==1);
    }
    async Task CheckTreeLayout()
    {
        phase="tree_layout_narrow_no_clip";
        var leaf=all[3] with{Title="对比两个版本在低功耗模式下启动时的首帧耗时和峰值内存，检查回归结果"};
        fakeList=[..all];
        fakeList[3]=leaf;
        fakeList.Add(all[5] with{Id=SampleId[..^3]+"112",ParentId=leaf.Id});
        await LoadList();
        await InspectSession(all[2]);
        phase="tree_layout_narrow_no_clip";
        fakeDraft=staged[chosen!.Id]=LocalText();
        window=SimulatedWindow();Toggle();
        foreach(var (width,height) in new[]{(1220,830),(940,630),(740,530)}){
            Width=width;Height=height;collapsed=false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            LayoutWindow();UpdateLayout();
            bool right=FitsWithin(Workspace,Heading,Pin,Find,Follow,Latest,More,Scroll,Draft,Check,Undo,ExitMode,SubmitOriginal,Status);
            bool left=FitsWithin(Rail,Search,AllTab,LiveOnly,DraftsOnly,Count,Sidebar,Summary,Help);
            bool heading=Descendants<TextBlock>(Sidebar).Any(b=>b.Text=="已置顶");
            if(!Rail.IsVisible||!SubmitOriginal.IsVisible||!Undo.IsVisible||!right||!left||!heading||!leaf.TreeCollapsed){
                checks["tree_frame"]=new{width,right,left,heading};
                throw new InvalidOperationException();
            }
            foreach(var s in new[]{all[0],all[1],all[2],leaf,all[4],all[7]}){
                var row=TreeRow(s);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Sidebar.UpdateLayout();
                var controls=Descendants<FrameworkElement>(row).Where(c=>c.Name is "RowTitle" or "RowTime" or
                    "TreeToggle" or "RowPin" or "RowGroup" or "RowStatus" or "Guides" or "RowMark").ToList();
                var guides=controls.Single(c=>c.Name=="Guides");
                var lines=Descendants<Border>(guides).Where(b=>b.Background?.ToString()=="#FFCFDCD9").ToArray();
                var toggle=(Button)controls.Single(c=>c.Name=="TreeToggle");
                var title=controls.Single(c=>c.Name=="RowTitle");
                double y=row.TranslatePoint(new Point(),Sidebar).Y;
                bool inside=FitsWithin(row,controls.Where(c=>c.Name!="Guides"||s.Depth>0)
                    .Where(c=>c.Name!="RowMark"||s.Mark!="").ToArray());
                bool fits=inside&&title.ActualWidth>=40&&
                    y>=-1&&y+row.ActualHeight<=Sidebar.ActualHeight+1&&lines.Length==s.VisualDepth&&
                    lines.All(b=>b.ActualWidth==1&&b.ActualHeight>=32)&&
                    lines.Zip(lines.Skip(1)).All(pair=>Math.Abs(pair.Second.TranslatePoint(new Point(),pair.First).X-14)<.5)&&
                    toggle.IsVisible==s.HasChildren&&(!s.HasChildren||toggle.ActualWidth>=22&&toggle.ActualHeight>=22)&&
                    (!s.TreeCollapsed||Descendants<Border>(toggle).Any(b=>b.Name=="TreeBadge"&&b.IsVisible&&b.ActualWidth>=14));
                if(!fits){
                    checks["tree_row"]=new{width,inside,y,rowHeight=row.ActualHeight,viewport=Sidebar.ActualHeight,
                        s.Depth,lineCount=lines.Length,titleWidth=title.ActualWidth,buttonWidth=toggle.ActualWidth};
                    throw new InvalidOperationException();
                }
            }
        }
        Expect("tree_layout_narrow_no_clip",leaf.VisualDepth==3);
        // At minimum width both the selected row and the sidebar can be hidden.
        // Recover must bring the row fully into the viewport without a second read.
        await InspectSession(all[7]);
        int start=simulatedCalls.Count;
        Press(TreeButtonFor(all[0]));
        bool paused=Paused();
        Press(CollapseNav);
        Press(Recover);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Sidebar.UpdateLayout();
        var recovered=Sidebar.ItemContainerGenerator.ContainerFromItem(all[7]) as ListBoxItem;
        double top=recovered?.TranslatePoint(new Point(),Sidebar).Y??-1;
        Expect("tree_recover_scrolls_to_selection",paused&&Listed&&chosen==all[7]&&Rail.IsVisible&&
            recovered is {IsSelected:true,IsVisible:true}&&top>=0&&top+recovered.ActualHeight<=Sidebar.ActualHeight+1&&
            simulatedCalls.Count==start);
        await InspectSession(all[2]);
    }
    static bool FitsWithin(FrameworkElement surface,params FrameworkElement[] controls)
    {
        var area=new Rect(-1,-1,surface.ActualWidth+2,surface.ActualHeight+2);
        var occupied=new List<Rect>();
        foreach(var control in controls.Where(c=>c.IsVisible)){
            var r=new Rect(control.TranslatePoint(new Point(),surface),control.RenderSize);
            if(r.Width<1||r.Height<1||!area.Contains(r)||
                System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(control)!=null)return false;
            r.Inflate(-.5,-.5);
            if(occupied.Any(old=>old.IntersectsWith(r)))return false;
            occupied.Add(r);
        }
        return true;
    }
    async Task CheckLayout()
    {
        phase="layout";
        fakeDraft=staged[SampleId]=LocalText();window=SimulatedWindow();Toggle();
        bool Fits(params FrameworkElement[] controls)
        {
            UpdateLayout();
            return FitsWithin(Workspace,controls);
        }
        int tested=0;
        foreach(var dimensions in new[]{(1220,830),(940,630),(740,530)}){
            Width=dimensions.Item1;Height=dimensions.Item2;collapsed=false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            LayoutWindow();UpdateLayout();
            var submit=SubmitOriginal.TranslatePoint(new Point(SubmitOriginal.ActualWidth,SubmitOriginal.ActualHeight),Workspace);
            if(submit.X>Workspace.ActualWidth+1||submit.Y>Workspace.ActualHeight+1||
                SubmitOriginal.ActualWidth<70||Scroll.ActualHeight<98||ExitMode.ActualWidth<53)
                throw new InvalidOperationException("layout");
            if(dimensions.Item1==740)Expect("model_narrow",ModelPicker.IsVisible&&ModelPicker.ActualWidth>=48&&Check.IsVisible&&
                FitsWithin(Ops,ModelPicker,ExitMode,Check,Undo,SubmitOriginal)&&LocalHint.Visibility==Visibility.Collapsed);
            Expect("layout_staged_controls",Fits(ExitMode,Check,Undo,SubmitOriginal,RemoteInfo,Draft,ClearDraft,DraftCount,
                Heading,Pin,Find,Follow,Latest,More,Scroll,Jump,Status));
            Draft.Text="  测试内容\n";OpenFind();
            Expect("layout_trim_controls",TrimDraft.IsVisible&&Fits(TrimDraft,RemoteInfo,ExitMode,Check,Undo,Restore,
                Draft,DraftTitle,DraftCount,ClearDraft,FindBar,Scroll,Status,Jump));
            CloseFind();Draft.Text=fakeDraft;
            Disconnected("auth");Toggle();
            Expect("layout_recovery_controls",Fits(Recover,AlertText,Scroll,RemoteInfo,Check,Draft,Status,Jump));
            await Run("recover",()=>Refresh());
            window=SimulatedWindow();Toggle();UpdateLayout();
            tested++;
        }
        checks["layouts"]=tested;
    }
}
