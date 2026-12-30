using System.Collections.Immutable;
using System.Text;

namespace ClaudeTailDesk;

internal abstract record MdBlock;
internal sealed record MdParagraph(ImmutableArray<MdInline> Content) : MdBlock;
internal sealed record MdHeading(int Level,ImmutableArray<MdInline> Content) : MdBlock;
internal sealed record MdCodeBlock(string Code,string Language) : MdBlock;
internal sealed record MdHorizontalRule : MdBlock;
internal sealed record MdBlockQuote(ImmutableArray<MdBlock> Blocks) : MdBlock;
internal sealed record MdList(ImmutableArray<MdListItem> Items) : MdBlock;
internal sealed record MdListItem(string Marker,bool? Checked,int VisualLevel,ImmutableArray<MdBlock> Blocks);
internal enum MdAlign { Left, Center, Right }
internal sealed record MdTable(ImmutableArray<MdAlign> Columns,ImmutableArray<MdRow> Rows) : MdBlock;
internal sealed record MdRow(ImmutableArray<ImmutableArray<MdInline>> Cells);

internal abstract record MdInline;
internal sealed record MdText(string Value) : MdInline;
internal sealed record MdLineBreak : MdInline;
internal sealed record MdCodeSpan(string Value) : MdInline;
internal abstract record MdSpan(ImmutableArray<MdInline> Children) : MdInline;
internal sealed record MdBold(ImmutableArray<MdInline> Children) : MdSpan(Children);
internal sealed record MdItalic(ImmutableArray<MdInline> Children) : MdSpan(Children);
internal sealed record MdBoldItalic(ImmutableArray<MdInline> Children) : MdSpan(Children);
internal sealed record MdStrike(ImmutableArray<MdInline> Children) : MdSpan(Children);
internal enum MdLinkKind { Session, Web, RemoteFile }
internal sealed record MdLink(MdLinkKind Kind,string Target,ImmutableArray<MdInline> Children) : MdSpan(Children);

// Syntax only. Source lines keep their CR until we know whether they belong to code.
internal static class MarkdownParser
{
    const int MaxDepth=6, MaxInlineDepth=12;
    static int Repeat(string line,int start)
    {
        int end=start+1;
        while(end<line.Length&&line[end]==line[start])end++;
        return end-start;
    }

    readonly record struct Fence(char Mark,int Width,string Language);
    static Fence ReadFence(string line)
    {
        int i=0;
        while(i<line.Length&&line[i]==' ')i++;
        if(i>3||i==line.Length||line[i] is not ('`' or '~'))return default;
        int n=Repeat(line,i);
        if(n<3)return default;
        var info=line[(i+n)..].Trim();
        return info.Contains(line[i])?default:new(line[i],n,info);
    }
    // A suffix maximum rejects unmatched openers in O(1). A forward scan then
    // only visits lines inside a confirmed block, once per nesting level.
    static int[] FenceEnds(string[] lines)
    {
        int ticks=0,tildes=0;
        var ends=new int[lines.Length];
        for(int i=lines.Length-1;i>=0;i--){
            var f=ReadFence(lines[i]);
            if(f.Width==0)continue;
            ref int max=ref (f.Mark=='`'?ref ticks:ref tildes);
            ends[i]=max>=f.Width?1:-1;
            if(f.Language.Length==0)max=Math.Max(max,f.Width);
        }
        return ends;
    }
    static MdCodeBlock ReadCode(string[] lines,ref int i)
    {
        var open=ReadFence(lines[i++]);
        int start=i;
        while(i<lines.Length){
            var f=ReadFence(lines[i]);
            if(f.Mark==open.Mark&&f.Width>=open.Width&&f.Language.Length==0)break;
            i++;
        }
        var code=string.Join("\n",lines,start,i-start);
        i++;
        return new(code.EndsWith('\r')?code[..^1]:code,open.Language);
    }
    internal static IEnumerable<(bool code,string value,string lang)> Parts(string text)
    {
        var lines=text.Split('\n');
        var ends=FenceEnds(lines);
        int start=0,count=0;
        for(int i=0;i<lines.Length&&count<24;){
            if(ends[i]!=1){i++;continue;}
            var plain=string.Join("\n",lines,start,i-start).Trim('\n');
            if(plain.Length!=0)yield return (false,plain,"");
            var code=ReadCode(lines,ref i);
            yield return (true,code.Code,code.Language);
            start=i;count++;
        }
        var tail=string.Join("\n",lines,start,lines.Length-start).Trim('\n');
        if(tail.Length!=0)yield return (false,tail,"");
    }

    internal static ImmutableArray<MdBlock> Parse(string text)=>Blocks(text.Split('\n'),0,0);
    static ImmutableArray<MdBlock> Blocks(string[] lines,int depth,int level)
    {
        var result=ImmutableArray.CreateBuilder<MdBlock>();
        var paragraph=ImmutableArray.CreateBuilder<MdInline>();
        var fences=FenceEnds(lines);
        void Flush(){
            if(paragraph.Count==0)return;
            result.Add(new MdParagraph(paragraph.ToImmutable()));
            paragraph.Clear();
        }
        void Append(string line,bool literal=false){
            if(paragraph.Count!=0)paragraph.Add(new MdLineBreak());
            if(literal)paragraph.Add(new MdText(line));
            else paragraph.AddRange(Inlines(line));
        }
        for(int i=0;i<lines.Length;){
            var line=lines[i].TrimEnd('\r');
            var trim=line.Trim();
            if(trim.Length==0){Flush();i++;continue;}
            if(fences[i]==1){
                Flush();
                result.Add(ReadCode(lines,ref i));
                continue;
            }
            if(fences[i]==-1){Append(line,true);i++;continue;}
            if(trim[0]=='#'){
                int h=Repeat(trim,0);
                if(h<=6&&h<trim.Length&&char.IsWhiteSpace(trim[h])){
                    var title=trim[h..].Trim();
                    int n=title.TrimEnd('#').Length;
                    if(n>0&&n<title.Length&&char.IsWhiteSpace(title[n-1]))title=title[..n].TrimEnd();
                    Flush();result.Add(new MdHeading(h,Inlines(title)));i++;continue;
                }
            }
            if(IsRule(trim)){Flush();result.Add(new MdHorizontalRule());i++;continue;}
            if(trim[0]=='>'){
                Flush();
                var quoted=new List<string>();
                while(i<lines.Length&&lines[i].TrimStart() is var q&&q.StartsWith('>')){
                    if(depth>=MaxDepth)Append(lines[i].TrimEnd('\r'),true);
                    else quoted.Add(q[(q.StartsWith("> ",StringComparison.Ordinal)?2:1)..]);
                    i++;
                }
                if(quoted.Count!=0)result.Add(new MdBlockQuote(Blocks([..quoted],depth+1,level)));
                Flush();continue;
            }
            if(i+1<lines.Length&&TryTable(lines,ref i,out var table)){
                Flush();result.Add(table);continue;
            }
            if(depth<MaxDepth&&ItemMarker(line) is Marker first){
                Flush();result.Add(ReadList(lines,ref i,first,depth,level));continue;
            }
            Append(line);i++;
        }
        Flush();
        return result.ToImmutable();
    }
    static bool IsRule(string s)
    {
        if(s.Length<3||s[0] is not ('-' or '_' or '*'))return false;
        int n=0;
        foreach(char c in s){
            if(c==s[0])n++;
            else if(!char.IsWhiteSpace(c))return false;
        }
        return n>=3;
    }

    readonly record struct Marker(int Indent,int Start,string Symbol,bool? Checked);
    static int Indent(string line,out int count,int limit=int.MaxValue)
    {
        int i=0;count=0;
        while(i<line.Length&&count<limit&&line[i] is ' ' or '\t')
            count+=line[i++]=='\t'?2:1;
        return i;
    }
    static Marker? ItemMarker(string line)
    {
        int start=Indent(line,out int indent),i=start;
        if(i==line.Length)return null;
        if(line[i] is '-' or '*' or '+')i++;
        else{
            while(i<line.Length&&char.IsAsciiDigit(line[i]))i++;
            if(i-start is <1 or >9||i==line.Length||line[i++]!='.')return null;
        }
        if(i==line.Length||!char.IsWhiteSpace(line[i]))return null;
        var symbol=line[start..i++];
        bool? check=null;
        if(i+3<line.Length&&line[i]=='['&&line[i+1] is 'x' or 'X' or ' '&&line[i+2]==']'&&char.IsWhiteSpace(line[i+3])){
            check=line[i+1]!=' ';i+=4;
        }
        return new(indent,i,symbol,check);
    }
    static MdList ReadList(string[] lines,ref int i,Marker first,int depth,int level)
    {
        int visual=Math.Min(3,level==0?first.Indent/2:level);
        var items=ImmutableArray.CreateBuilder<MdListItem>();
        while(i<lines.Length&&ItemMarker(lines[i]) is Marker m&&m.Indent==first.Indent&&!IsRule(lines[i].Trim())){
            var body=new List<string>{lines[i++][m.Start..]};
            while(i<lines.Length){
                int skip=Indent(lines[i],out int spaces,m.Indent+2);
                if(spaces<=m.Indent&&!string.IsNullOrWhiteSpace(lines[i]))break;
                body.Add(lines[i++][skip..]);
            }
            items.Add(new(m.Symbol,m.Checked,visual,Blocks([..body],depth+1,visual+1)));
        }
        return new(items.ToImmutable());
    }

    // Match equal-length runs, without scanning to the end repeatedly on a miss.
    static Dictionary<int,int> CodeEnds(string s)
    {
        var next=new Dictionary<int,int>();
        var last=new Dictionary<int,int>();
        for(int i=0;i<s.Length;){
            if(s[i]!='`'){i++;continue;}
            int n=Repeat(s,i);
            if(last.TryGetValue(n,out int start))next[start]=i;
            last[n]=i;i+=n;
        }
        return next;
    }
    static List<string>? Cells(string source)
    {
        if(!source.Contains('|'))return null;
        var line=source.Trim();
        var ticks=CodeEnds(line);
        var cells=new List<string>();
        int start=0;
        for(int i=0;i<line.Length;i++){
            if(line[i]=='\\'){i++;continue;}
            if(ticks.TryGetValue(i,out int close)){i=close+Repeat(line,i)-1;continue;}
            if(line[i]!='|')continue;
            if(i!=0)cells.Add(line[start..i].Trim());
            start=i+1;
        }
        if(start==0)return null;
        if(start<line.Length)cells.Add(line[start..].Trim());
        return cells;
    }
    static bool TryTable(string[] lines,ref int i,out MdTable table)
    {
        table=null!;
        if(!lines[i].Contains('|')||!lines[i+1].Contains('-')||
            Cells(lines[i+1]) is not {Count:>0 and <=128} separators)return false;
        var columns=ImmutableArray.CreateBuilder<MdAlign>();
        foreach(var sep in separators){
            int a=sep.StartsWith(':')?1:0,b=sep.Length-(sep.EndsWith(':')?1:0);
            if(a>=b||sep.AsSpan(a,b-a).ContainsAnyExcept('-'))return false;
            columns.Add(b==sep.Length?MdAlign.Left:a==1?MdAlign.Center:MdAlign.Right);
        }
        if(Cells(lines[i]) is not {} header||header.Count!=columns.Count)return false;
        var rows=ImmutableArray.CreateBuilder<MdRow>();
        void AddRow(List<string> cells){
            var row=ImmutableArray.CreateBuilder<ImmutableArray<MdInline>>();
            for(int c=0;c<columns.Count;c++)row.Add(c<cells.Count?Inlines(cells[c]):[]);
            rows.Add(new(row.ToImmutable()));
        }
        AddRow(header);i+=2;
        // Bound ragged-row padding and the number of WPF controls created by a
        // single table. Excess lines remain available to the normal block reader.
        while(i<lines.Length&&(rows.Count+1)*columns.Count<=2048&&Cells(lines[i]) is {} cells){
            AddRow(cells);i++;
        }
        table=new(columns.ToImmutable(),rows.ToImmutable());return true;
    }

    static bool WebPrefix(ReadOnlySpan<char> s)=>s.StartsWith("https://",StringComparison.OrdinalIgnoreCase)
        ||s.StartsWith("http://",StringComparison.OrdinalIgnoreCase);
    static bool FileLocation(ReadOnlySpan<char> suffix)
    {
        static bool Digits(ReadOnlySpan<char> s)=>!s.IsEmpty&&!s.ContainsAnyExceptInRange('0','9');
        int separator=suffix.IndexOfAny(':','-');
        return separator<0?Digits(suffix):Digits(suffix[..separator])&&Digits(suffix[(separator+1)..]);
    }
    internal static MdLinkKind? Classify(string raw,out string target)
    {
        target=raw.Trim();
        if(target.Length==0||target.Any(char.IsControl))return null;
        if(target[0]=='#')
            return target.Length==43&&target.StartsWith("#local_",StringComparison.Ordinal)&&
                Guid.TryParseExact(target.AsSpan(7),"D",out _)?MdLinkKind.Session:null;
        if(WebPrefix(target))
            return !target.Any(char.IsWhiteSpace)&&!target.Contains('\\')&&
                Uri.TryCreate(target,UriKind.Absolute,out var web)&&web.Scheme is "http" or "https"&&web.Host.Length>0
                ?MdLinkKind.Web:null;
        if(target.StartsWith("file://",StringComparison.OrdinalIgnoreCase)){
            if(!Uri.TryCreate(target,UriKind.Absolute,out var file)||!file.IsFile||
                file.LocalPath.Length==0||file.LocalPath.Any(char.IsControl))return null;
            target=file.LocalPath;
            return MdLinkKind.RemoteFile;
        }
        if(target.IndexOfAny(['<','>','"','|','?','*'])>=0||target.StartsWith("//",StringComparison.Ordinal))return null;
        // Only a drive prefix may precede the path. Check the path itself
        // before accepting :line, :line:column or :start-end.
        int start=target.Length>=3&&char.IsAsciiLetter(target[0])&&target[1]==':'&&target[2] is '\\' or '/'?2:0;
        if(start!=0&&target.AsSpan(start).StartsWith("//",StringComparison.Ordinal))return null;
        int colon=target.IndexOf(':',start);
        var path=colon<0?target.AsSpan():target.AsSpan(0,colon);
        if(!path.ContainsAny('/','\\','.')||colon>=0&&!FileLocation(target.AsSpan(colon+1)))return null;
        return MdLinkKind.RemoteFile;
    }

    const string Escapes="*_`[]()|~\\";
    static bool Escaped(string line,int i)=>line[i]=='\\'&&i+1<line.Length&&Escapes.Contains(line[i+1]);
    readonly record struct Destination(int LabelEnd,int End,bool ValidDepth);
    static Dictionary<int,Destination> Destinations(string s,Dictionary<int,int> ticks)
    {
        var links=new Dictionary<int,Destination>();
        var stack=new Stack<int>();
        for(int i=0;i<s.Length;i++){
            if(Escaped(s,i)){i++;continue;}
            if(ticks.TryGetValue(i,out int close)){i=close+Repeat(s,i)-1;continue;}
            if(s[i]=='[')stack.Push(i);
            if(s[i]!=']'||!stack.TryPop(out int left)||i+1>=s.Length||s[i+1]!='(')continue;
            // Consume a destination once. An overly nested image or invalid
            // scheme must not fall through to bare-URL detection inside it.
            int labelEnd=i,balance=0;
            bool valid=true;
            for(i+=2;i<s.Length;i++){
                if(Escaped(s,i)){i++;continue;}
                if(s[i]=='('&&++balance>1)valid=false;
                if(s[i]==')'&&balance--==0)break;
            }
            if(i<s.Length)links[left]=new(labelEnd,i,valid);
        }
        return links;
    }
    static bool ValidAttributes(ReadOnlySpan<char> tail)
    {
        static bool NameStart(char c)=>char.IsAsciiLetter(c)||c is '_' or ':';
        while(!tail.IsEmpty){
            if(!char.IsWhiteSpace(tail[0]))return false;
            tail=tail.TrimStart();
            if(tail.IsEmpty)return true;
            if(!NameStart(tail[0]))return false;
            int n=1;
            while(n<tail.Length&&(NameStart(tail[n])||char.IsAsciiDigit(tail[n])||tail[n] is '.' or '-'))n++;
            tail=tail[n..];
            var assignment=tail.TrimStart();
            if(assignment.IsEmpty||assignment[0]!='=')continue; // Boolean attribute
            tail=assignment[1..].TrimStart();
            if(tail.IsEmpty)return false;
            if(tail[0] is '"' or '\''){
                int close=tail[1..].IndexOf(tail[0]);
                if(close<0)return false;
                tail=tail[(close+2)..];
            }else{
                int length=0;
                while(length<tail.Length&&!char.IsWhiteSpace(tail[length])){
                    if(tail[length] is '"' or '\'' or '=' or '<' or '>' or '`')return false;
                    length++;
                }
                tail=tail[length..];
            }
        }
        return true;
    }
    static int LiteralEnd(string line,int start,int end,int lastComment,out string? tag)
    {
        tag=null;
        if(line.AsSpan(start).StartsWith("<!--",StringComparison.Ordinal)){
            if(start+4>lastComment)return -1;
            return line.IndexOf("-->",start+4,StringComparison.Ordinal)+3;
        }
        if(end<0)return -1;
        int i=start+1;
        if(line[i] is '!' or '?')return i+1<end-1&&char.IsAsciiLetter(line[i+1])?end:-1;
        bool closing=line[i]=='/';
        if(closing)i++;
        if(i>=end-1||!char.IsAsciiLetter(line[i]))return -1;
        int name=i++;
        while(char.IsAsciiLetterOrDigit(line[i])||line[i]=='-')i++;
        var tail=line.AsSpan(i,end-1-i);
        if(closing){
            if(!tail.IsWhiteSpace())return -1;
        }else{
            bool selfClosing=!tail.IsEmpty&&tail[^1]=='/';
            if(!ValidAttributes(selfClosing?tail[..^1]:tail))return -1;
            if(selfClosing)return end;
        }
        tag=line[name..i];
        return end;
    }
    static int[]? LiteralEnds(string line)
    {
        int first=line.IndexOf('<'),last=line.LastIndexOf('>');
        if(first<0||first>=last)return null;
        // Each state holds the exclusive end reachable from the suffix, or -1.
        // Crossing a quote swaps the unquoted and corresponding quoted states.
        // An unquoted '<' invalidates an earlier start. At most one candidate
        // per quote state can overlap, so attribute validation stays linear.
        var ends=new int[last+1];
        int end=-1,single=-1,dbl=-1;
        for(int i=last;i>=first;i--){
            switch(line[i]){
                case '>':end=i+1;break;
                case '\'':(end,single)=(single,end);break;
                case '"':(end,dbl)=(dbl,end);break;
                case '<':ends[i]=end;end=-1;break;
            }
        }
        // Pair same-line elements so Markdown and URLs inside stay literal.
        int lastComment=line.LastIndexOf("-->",StringComparison.Ordinal);
        var open=new Dictionary<string,Stack<int>>(StringComparer.OrdinalIgnoreCase);
        for(int i=first;i<last;i++){
            if(line[i]!='<')continue;
            end=ends[i]=LiteralEnd(line,i,ends[i],lastComment,out var tag);
            if(end<0)continue;
            if(tag!=null){
                if(line[i+1]=='/'){
                    if(open.TryGetValue(tag,out var starts)&&starts.TryPop(out int start))ends[start]=end;
                }else{
                    if(!open.TryGetValue(tag,out var starts))open[tag]=starts=new();
                    starts.Push(i);
                }
            }
            // A '<' inside a quote/comment is not itself a validated opener.
            Array.Clear(ends,i+1,end-i-1);
            i=end-1;
        }
        return ends;
    }
    static int UrlEnd(string s,int start)
    {
        int i=start,round=0,square=0;
        for(;i<s.Length;i++){
            char c=s[i];
            if(char.IsWhiteSpace(c)||"。！？，、；：）」』】》“”‘’<>\"'`".Contains(c))break;
            if(c=='(')round++;
            if(c=='[')square++;
            if(c==')'&&--round<0||c==']'&&--square<0)break;
        }
        while(i>start&&".,;:*~".Contains(s[i-1]))i--;
        return i;
    }

    // Paired styles are accumulated in bounded frames. An unmatched frame
    // unwinds into the original marker plus its children, never swallowing text.
    sealed class Frame(string delimiter,int start)
    {
        public readonly string Delimiter=delimiter;
        public readonly int Start=start;
        public readonly List<MdInline> Content=[];
        public MdSpan Finish()=>Delimiter switch{
            "***"=>new MdBoldItalic([..Content]),
            "**" or "__"=>new MdBold([..Content]),
            "~~"=>new MdStrike([..Content]),
            _=>new MdItalic([..Content])
        };
    }
    static bool Word(char c)=>char.IsLetterOrDigit(c)||c=='_';
    static bool Edge(string line,int pos,int step,string marker)
    {
        if(pos<0||pos>=line.Length)return false;
        if(!char.IsWhiteSpace(line[pos]))return true;
        int next=pos+step;
        return marker is "**" or "__"&&line[pos]==' '&&next>=0&&next<line.Length&&!char.IsWhiteSpace(line[next]);
    }
    internal static ImmutableArray<MdInline> Inlines(string line,bool allowLinks=true)
    {
        if(line.Length==0)return [];
        var stack=new Stack<Frame>();
        var current=new Frame("",0);
        var plain=new StringBuilder();
        void Flush(){
            if(plain.Length==0)return;
            current.Content.Add(new MdText(plain.ToString()));plain.Clear();
        }
        void Add(MdInline item){Flush();current.Content.Add(item);}
        var ticks=CodeEnds(line);
        var links=Destinations(line,ticks);
        var literals=LiteralEnds(line);
        for(int i=0;i<line.Length;){
            char c=line[i];
            if(Escaped(line,i)){plain.Append(line[i+1]);i+=2;continue;}
            if(c=='`'){
                int width=Repeat(line,i);
                if(ticks.TryGetValue(i,out int close)){
                    var value=line[(i+width)..close];
                    if(value.StartsWith(' ')&&value.EndsWith(' ')&&value.AsSpan().ContainsAnyExcept(' '))value=value[1..^1];
                    Add(new MdCodeSpan(value));i=close+width;
                }else{plain.Append(c,width);i+=width;}
                continue;
            }
            // Leave tags and their attributes entirely literal, including URLs.
            if(c=='<'&&literals!=null&&i<literals.Length&&literals[i]>i){
                int end=literals[i];
                plain.Append(line,i,end-i);
                i=end;continue;
            }
            bool image=c=='!';
            int left=image?i+1:i;
            if((image||c=='[')&&links.TryGetValue(left,out var dest)){
                int right=dest.LabelEnd,endLink=dest.End;
                var raw=line[(right+2)..endLink].Trim();
                if(raw.StartsWith('<')&&raw.EndsWith('>'))raw=raw[1..^1];
                if(!image&&allowLinks&&dest.ValidDepth&&right>left+1&&Classify(raw,out var target) is MdLinkKind kind)
                    Add(new MdLink(kind,target,Inlines(line[(left+1)..right],false)));
                else plain.Append(line,i,endLink+1-i);
                i=endLink+1;continue;
            }
            if(allowLinks&&c is 'h' or 'H'&&(i==0||!char.IsAsciiLetterOrDigit(line[i-1]))&&WebPrefix(line.AsSpan(i))){
                int end=UrlEnd(line,i);
                var url=line[i..end];
                if(Classify(url,out _) is MdLinkKind.Web)Add(new MdLink(MdLinkKind.Web,url,[new MdText(url)]));
                else plain.Append(url);
                i=end;continue;
            }
            if(c is '*' or '_' or '~'){
                int width=Repeat(line,i),after=i+width;
                if(c=='~'?width!=2:width>(c=='_'?2:3)){
                    plain.Append(c,width);i=after;continue;
                }
                var mark=line[i..after];
                bool canClose=current.Delimiter==mark&&Edge(line,i-1,-1,mark)&&
                    (c!='_'||after==line.Length||!Word(line[after]))&&i>current.Start&&
                    (i-current.Start>2||!string.IsNullOrWhiteSpace(line[current.Start..i]));
                if(canClose){
                    Flush();
                    var span=current.Finish();
                    current=stack.Pop();current.Content.Add(span);
                }else if(stack.Count<MaxInlineDepth&&Edge(line,after,1,mark)&&(c!='_'||i==0||!Word(line[i-1]))){
                    Flush();stack.Push(current);current=new(mark,after);
                }else plain.Append(mark);
                i=after;continue;
            }
            plain.Append(c);i++;
        }
        Flush();
        while(stack.TryPop(out var parent)){
            parent.Content.Add(new MdText(current.Delimiter));
            parent.Content.AddRange(current.Content);current=parent;
        }
        return [..current.Content];
    }
}
