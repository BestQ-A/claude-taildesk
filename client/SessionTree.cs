namespace ClaudeTailDesk;

// A directory can itself be called "已置顶". Keep the section identity independent
// of its display text, and count matches rather than WPF's context rows.
public sealed record SessionSection(string Name,bool Pinned,int Matches);
internal readonly record struct TreeDecoration(int Depth,bool Pinned,int Descendants,bool Collapsed,bool Context,
    SessionSection? Section,string? Hint);

internal sealed class SessionTree
{
    sealed class Node(Session item,bool pinned)
    {
        public readonly Session Item=item;
        public readonly bool Pinned=pinned;
        public Node? Parent,ViewParent;
        public readonly List<Node> Children=[];
        public bool Direct,Included,InPinned;
        public string RootGroup="";
        public int Depth,Descendants,Matches;
        public long? LatestActive;
        public long Latest;
        public long SubtreeStamp=>LatestActive is long active?Math.Max(Item.Stamp,active):Latest;
    }

    readonly Dictionary<string,Node> nodes;
    public readonly List<Session> Rows=[],Candidates=[];
    public int Matches {get;private set;}
    public bool Filtering {get;}
    public bool Grouped {get;}

    // Follow parent pointers iteratively, even for very deep or malformed input.
    // Only the cycle members lose their parents. Branches leading into them survive.
    List<Node> ParentsFirst()
    {
        foreach(var n in nodes.Values)
            if(!string.IsNullOrEmpty(n.Item.ParentId)&&n.Item.ParentId!=n.Item.Id)
                n.Parent=nodes.GetValueOrDefault(n.Item.ParentId);
        var done=new HashSet<Node>();
        var order=new List<Node>();
        var path=new List<Node>();
        var visiting=new HashSet<Node>();
        foreach(var start in nodes.Values){
            if(done.Contains(start))continue;
            path.Clear();visiting.Clear();
            for(Node? n=start;n!=null&&!done.Contains(n);n=n.Parent){
                if(!visiting.Add(n)){
                    for(int i=path.IndexOf(n);i<path.Count;i++)path[i].Parent=null;
                    break;
                }
                path.Add(n);
            }
            for(int i=path.Count-1;i>=0;i--){
                done.Add(path[i]);
                order.Add(path[i]);
            }
        }
        return order;
    }

    public IEnumerable<string> Ancestors(string id)
    {
        for(var n=nodes.GetValueOrDefault(id);n?.Parent!=null;n=n.Parent)
            yield return n.Parent.Item.Id;
    }

    public SessionTree(IEnumerable<Session> all,ViewPreferences prefs,string query,bool live,bool drafts,Func<Session,bool> hasDraft)
    {
        nodes=all.DistinctBy(s=>s.Id).ToDictionary(s=>s.Id,s=>new Node(s,prefs.IsPinned(s.Id)),StringComparer.Ordinal);
        var order=ParentsFirst();
        var terms=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        Filtering=live||drafts||terms.Length>0;
        // Match first, then include all necessary ancestors in a single upward pass.
        for(int i=order.Count-1;i>=0;i--){
            var n=order[i];
            var s=n.Item;
            if((!prefs.HideArchived||!s.Archived)&&terms.All(t=>
                s.Title.Contains(t,StringComparison.OrdinalIgnoreCase)||s.Group.Contains(t,StringComparison.OrdinalIgnoreCase)||
                s.Id.Contains(t,StringComparison.OrdinalIgnoreCase))){
                Candidates.Add(s);
                n.Direct=(!live||s.Online)&&(!drafts||hasDraft(s));
                if(n.Direct)Matches++;
            }
            n.Included|=n.Direct;
            if(Filtering&&n.Included&&n.Parent!=null)n.Parent.Included=true;
        }

        var roots=new List<Node>();
        foreach(var n in order){
            var parent=n.Parent;
            bool lift=n.Pinned&&parent?.InPinned!=true;
            n.InPinned=lift||parent?.InPinned==true;
            n.RootGroup=parent?.RootGroup??n.Item.Group;
            // Only an independent pin starts a new depth origin. Bridge hidden
            // archives for rendering without shortening the actual parent chain.
            n.Depth=lift||parent==null?0:parent.Depth+1;
            n.ViewParent=lift?null:parent is {Included:true}?parent:parent?.ViewParent;
            if(!n.Included){n.Item.SetTree(new(n.Depth,n.Pinned,0,false,false,null,null));continue;}
            if(n.ViewParent==null)roots.Add(n);
            else n.ViewParent.Children.Add(n);
        }

        // Collapse is applied after aggregation so a closed tree still has a stable
        // rank and badge. An archived leaf cannot raise its active parent's rank.
        for(int i=order.Count-1;i>=0;i--){
            var n=order[i];
            if(!n.Included)continue;
            n.Matches=n.Direct?1:0;
            n.Latest=n.Item.Stamp;
            if(!n.Item.Archived)n.LatestActive=n.Item.Stamp;
            foreach(var child in n.Children){
                n.Descendants+=1+child.Descendants;
                n.Matches+=child.Matches;
                n.Latest=Math.Max(n.Latest,child.Latest);
                if(child.LatestActive is long t)n.LatestActive=Math.Max(n.LatestActive??t,t);
            }
        }
        Grouped=prefs.GroupByProject||roots.Any(n=>n.InPinned);
        var sections=roots.GroupBy(n=>(n.InPinned,Name:n.InPinned?"已置顶":prefs.GroupByProject?n.RootGroup:"会话"))
            .OrderByDescending(g=>g.Key.InPinned).ThenByDescending(g=>g.Max(n=>n.SubtreeStamp))
            .ThenBy(g=>g.Key.Name,StringComparer.Ordinal);
        foreach(var group in sections){
            var section=new SessionSection(group.Key.Name,group.Key.InPinned,group.Sum(n=>n.Matches));
            Flatten(group,section,prefs);
        }
    }

    static IEnumerable<Node> Sorted(IEnumerable<Node> siblings)=>siblings.OrderBy(n=>n.Item.Archived)
        .ThenByDescending(n=>n.SubtreeStamp).ThenByDescending(n=>n.Item.Stamp).ThenBy(n=>n.Item.Id,StringComparer.Ordinal);

    void Flatten(IEnumerable<Node> roots,SessionSection section,ViewPreferences prefs)
    {
        var stack=new Stack<(Node node,bool visible)>();
        foreach(var root in Sorted(roots).Reverse())stack.Push((root,true));
        while(stack.TryPop(out var entry)){
            var (n,visible)=entry;
            bool fold=n.Children.Count>0&&!Filtering&&
                (prefs.NodeCollapsed(n.Item.Id)??n.Children.All(c=>c.LatestActive==null));
            string hint=n.Depth==0&&n.Pinned&&n.Parent!=null?"来自 "+n.Parent.Item.Title:"";
            n.Item.SetTree(new(n.Depth,n.Pinned,n.Descendants,fold,!n.Direct,section,hint));
            if(visible)Rows.Add(n.Item);
            foreach(var child in Sorted(n.Children).Reverse())stack.Push((child,visible&&!fold));
        }
    }
}
