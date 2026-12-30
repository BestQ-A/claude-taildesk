using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeTailDesk;

// View state is deliberately separate from session content. The file never holds drafts,
// history, query strings, project paths, user names, or readable session identifiers.
internal sealed class ViewPreferences
{
    const int LatestSchema=1;
    const int MaxBytes=512_000;
    readonly string? file;
    readonly HashSet<string> pins=new(StringComparer.Ordinal);
    readonly HashSet<string> collapsedNodes=new(StringComparer.Ordinal),expandedNodes=new(StringComparer.Ordinal);
    public int FontSize {get;private set;}=15;
    public bool Collapsed {get;private set;}
    public bool NotifyOnReply {get;private set;}=true;
    public bool GroupByProject {get;private set;}
    public bool HideArchived {get;private set;}
    public bool InspectorOpen {get;private set;}
    public int InspectorWidth {get;private set;}=420;
    public bool LoadFailed {get;private set;}
    bool pending;
    sealed record Snapshot(int Schema,int FontSize,bool Collapsed,string[] Pins,bool NotifyOnReply=true,
        bool GroupByProject=false,bool HideArchived=false,string[]? CollapsedNodes=null,string[]? ExpandedNodes=null,
        bool InspectorOpen=false,int InspectorWidth=420);

    // Schema 1 hashed the lower-case SSH alias and the session ID. Imported
    // aliases keep that slug, so their existing keys require no migration.
    string scope;
    public void BindHost(string hostId)=>scope=hostId;
    public ViewPreferences(string? path=null,string hostId="")
    {
        scope=hostId;
        file=path;
        if(path==null || !File.Exists(path))return;
        try
        {
            if(new FileInfo(path).Length>MaxBytes)throw new InvalidDataException();
            var p=JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(path));
            if(p?.Schema!=LatestSchema || p.Pins==null)throw new InvalidDataException();
            FontSize=Math.Clamp(p.FontSize,13,21);
            Collapsed=p.Collapsed;
            NotifyOnReply=p.NotifyOnReply;
            GroupByProject=p.GroupByProject;
            HideArchived=p.HideArchived;
            InspectorOpen=p.InspectorOpen;
            InspectorWidth=Math.Clamp(p.InspectorWidth,320,760);
            LoadKeys(p.Pins,pins);
            LoadKeys(p.CollapsedNodes,collapsedNodes);
            LoadKeys(p.ExpandedNodes,expandedNodes);
            expandedNodes.ExceptWith(collapsedNodes);
        }
        catch(Exception e) when(e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        { LoadFailed=true; }
    }
    static void LoadKeys(string[]? keys,HashSet<string> target)
    {
        foreach(var key in keys??[])
            if(key is {Length:64} && key.All(Uri.IsHexDigit))target.Add(key.ToUpperInvariant());
    }
    internal static string DefaultPath=>ClientDataPaths.ViewFile;
    public static ViewPreferences Load()=>new(DefaultPath);
    string Key(string id)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope+":"+id)));
    public bool IsPinned(string id)=>pins.Contains(Key(id));
    public bool TogglePin(string id)
    {
        string k=Key(id);
        if(!pins.Add(k))pins.Remove(k);
        return Save();
    }
    public bool SetFont(int size){FontSize=Math.Clamp(size,13,21);return Save();}
    public bool SetCollapsed(bool value){Collapsed=value;return Save();}
    public bool SetInspector(bool open,int width)
    {
        InspectorOpen=open;
        InspectorWidth=Math.Clamp(width,320,760);
        return Save();
    }
    public bool SetNotifyOnReply(bool value){NotifyOnReply=value;return Save();}
    public bool SetGroupByProject(bool value){GroupByProject=value;return Save();}
    public bool SetHideArchived(bool value){HideArchived=value;return Save();}
    public bool? NodeCollapsed(string id)
    {
        string key=Key(id);
        return collapsedNodes.Contains(key)?true:expandedNodes.Contains(key)?false:null;
    }
    void SetNode(string id,bool collapse)
    {
        string key=Key(id);
        (collapse?expandedNodes:collapsedNodes).Remove(key);
        (collapse?collapsedNodes:expandedNodes).Add(key);
    }
    public bool SetNodeCollapsed(string id,bool collapse){SetNode(id,collapse);return Save();}
    public bool Reveal(IEnumerable<string> ancestors,bool archived)
    {
        bool changed=archived&&HideArchived;
        if(archived)HideArchived=false;
        foreach(var id in ancestors){
            if(NodeCollapsed(id)==false)continue;
            SetNode(id,false);
            changed=true;
        }
        return !changed||Save();
    }
    bool Save()
    {
        if(file==null)return true;
        if(LoadFailed || pending)return false;
        pending=true;
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var data=JsonSerializer.SerializeToUtf8Bytes(new Snapshot(LatestSchema,FontSize,Collapsed,[..pins],
                NotifyOnReply,GroupByProject,HideArchived,[..collapsedNodes],[..expandedNodes],InspectorOpen,InspectorWidth));
            if(data.Length>MaxBytes)return false;
            File.WriteAllBytes(temp,data);
            File.Move(temp,file,true);
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {return false;}
        finally
        {
            pending=false;
            try {if(File.Exists(temp))File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
