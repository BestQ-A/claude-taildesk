using System.Windows;
using System.Windows.Controls;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    static IEnumerable<MdLink> InlineLinks(IEnumerable<MdInline> nodes)
    {
        foreach(var node in nodes){
            if(node is MdLink link)yield return link;
            else if(node is MdSpan span)
                foreach(var nested in InlineLinks(span.Children))yield return nested;
        }
    }
    static IEnumerable<MdLink> BlockLinks(MdBlock block)=>block switch{
        MdHeading heading=>InlineLinks(heading.Content),
        MdParagraph body=>InlineLinks(body.Content),
        MdList items=>items.Items.SelectMany(i=>i.Blocks).SelectMany(BlockLinks),
        MdBlockQuote quote=>quote.Blocks.SelectMany(BlockLinks),
        MdTable table=>table.Rows.SelectMany(r=>r.Cells).SelectMany(c=>InlineLinks(c)),
        _=>[]
    };
    IEnumerable<MdLink> Deliverables()
    {
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var others=new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in turns)
            foreach(var link in MarkdownParser.Parse(row.Text).SelectMany(BlockLinks)){
                if(link.Kind==MdLinkKind.RemoteFile?files.Add(link.Target.Replace('\\','/')):others.Add(link.Target))
                    yield return link;
            }
    }
    static string Category(MdLink link)=>link.Kind switch{
        MdLinkKind.Web=>"网页",MdLinkKind.Session=>"关联会话",
        _=>IsHtml(ParseLocation(link.Target).Path)?"HTML 页面":"文件"
    };
    void UpdateWorkspaceLinks()
    {
        if(!prefs.InspectorOpen)return;
        bool overview=OverviewTab.IsChecked==true;
        if(!overview&&(WebTab.IsChecked!=true||webHost.CurrentUrl!=null))return;
        var panel=overview?OverviewRows:WebLinks;
        panel.Children.Clear();
        if(overview&&chosen!=null){
            var card=new StackPanel();
            card.Children.Add(WsLabel(chosen.Group+"   ·   "+chosen.Activity,true));
            card.Children.Add(WsLabel(chosen.Title));
            if(chosen.ModelSummary!="")card.Children.Add(WsLabel("模型："+chosen.ModelSummary));
            panel.Children.Add(new Border{Child=card,Background=Ink("#E6F1ED"),CornerRadius=new CornerRadius(9),Padding=new Thickness(6,0,6,6)});
            foreach(var related in all.Where(s=>s.Id==chosen.ParentId||s.ParentId==chosen.Id)){
                bool parent=related.Id==chosen.ParentId;
                var row=WorkspaceRow(related.Title,parent?"\uE74A":"\uE74B",related.Title,
                    ()=>FollowLink(new MdLink(MdLinkKind.Session,"#"+related.Id,[])),parent?"父会话":"子会话");
                row.Tag=related;
                panel.Children.Add(row);
            }
        }
        var links=Deliverables().ToLookup(Category);
        panel.Children.Add(WsLabel(overview?"本会话文件与链接（交付物）":"会话中的网页",true));
        int count=0;
        string[] groups=overview?["HTML 页面","文件","网页","关联会话"]:["HTML 页面","网页"];
        foreach(string group in groups){
            if(!links.Contains(group))continue;
            panel.Children.Add(WsLabel(group+"  ·  "+links[group].Count()));
            foreach(var link in links[group]){
                string title=link.Kind==MdLinkKind.Session?LinkedSession(link.Target)?.Title??"会话不可用":link.Target;
                string icon=link.Kind switch{MdLinkKind.Session=>"\uE8BD",MdLinkKind.Web=>"\uE774",_=>group=="文件"?"\uE8A5":"\uE943"};
                var row=WorkspaceRow(title,icon,LinkTip(link),()=>FollowLink(link));
                row.Tag=link;panel.Children.Add(row);count++;
            }
        }
        if(count==0)panel.Children.Add(WsMessage(overview?"已加载的消息中暂无文件或链接。":"选择 HTML 文件，或在地址栏输入 https 网址。"));
    }
}
