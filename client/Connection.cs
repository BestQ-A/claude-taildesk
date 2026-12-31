using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.ComponentModel;
using System.Windows;

namespace ClaudeTailDesk;

public sealed record ModelOption(string Id,string Label,string Family="",string Section="main",string Effort="",string Source="");

public sealed record Session(string Id,string Title,string Project,bool Archived,long Stamp,bool Readable,
    bool Ready,int Segments,string State) : INotifyPropertyChanged
{
    public string Model {get;init;}="";
    public string ModelLabel {get;init;}="";
    public string Effort {get;init;}="";
    [JsonIgnore] public string DisplayModel=>!string.IsNullOrEmpty(ModelLabel)?ModelLabel:Model;
    [JsonIgnore] public string EffortLabel=>Effort switch{
        "low"=>"Low","medium"=>"Medium","high"=>"High","xhigh"=>"XHigh","max"=>"Max","auto"=>"Auto",_=>""};
    [JsonIgnore] public string ModelSummary=>DisplayModel==""?"":EffortLabel==""?DisplayModel:$"{DisplayModel} ({EffortLabel})";
    public string BlockedReason {get;init;}="";
    public int WaitSeconds {get;init;}
    public string ParentId {get;init;}="";
    public string SpawnKind {get;init;}="";
    TreeDecoration tree;
    [JsonIgnore] public int Depth=>tree.Depth;
    [JsonIgnore] public int VisualDepth=>Math.Min(Depth,3);
    [JsonIgnore] public bool HasParentIndent=>Depth>0;
    [JsonIgnore] public Thickness IndentMargin=>new(VisualDepth*14,0,0,0);
    [JsonIgnore] public IEnumerable<int> GuideLevels=>Enumerable.Range(0,VisualDepth);
    [JsonIgnore] public int DescendantCount=>tree.Descendants;
    [JsonIgnore] public bool HasChildren=>DescendantCount>0;
    [JsonIgnore] public bool TreeCollapsed=>tree.Collapsed;
    [JsonIgnore] public bool IsContext=>tree.Context;
    [JsonIgnore] public SessionSection? Section=>tree.Section;
    [JsonIgnore] public string SectionName=>Section?.Name??"";
    [JsonIgnore] public string ParentHint=>tree.Hint??"";
    [JsonIgnore] public string TreeLabel=>ParentHint==""?Group:ParentHint;
    [JsonIgnore] public string TreeTip=>$"{(TreeCollapsed?"展开":"收起")} {DescendantCount} 个子会话";
    [JsonIgnore] public string TreeArrow=>TreeCollapsed?"\uE76C":"\uE70D";
    [JsonIgnore] public bool Online=>!Archived && State is "idle" or "busy" or "waiting";
    [JsonIgnore] public bool Pinned=>tree.Pinned;
    [JsonIgnore] public string Mark{get;private set;}="";
    [JsonIgnore] public string Suffix=>Id.Length>8?Id[^8..]:Id;
    [JsonIgnore] public string Group=>Project.Length==0 ? "无项目名" : Project;
    [JsonIgnore] public string Time {
        get {
            if(Stamp==0)return "—";
            var when=DateTimeOffset.FromUnixTimeMilliseconds(Stamp).LocalDateTime;
            int days=(DateTime.Today-when.Date).Days;
            return days switch {0=>when.ToString("HH:mm"),1=>"昨天",_=>when.ToString(when.Year==DateTime.Today.Year?"MM/dd":"yy/MM/dd")};
        }
    }
    [JsonIgnore] public string Activity=>Archived ? "已归档" : State switch {
        "idle"=>Ready?"空闲":BlockedReason=="recent"?"冷却中":"待核对","waiting"=>"待确认",
        "busy"=>"执行中","history"=>"历史","unknown"=>"未核实",_=>"未知"};
    [JsonIgnore] public string Color=>Archived?"#969FA7":State switch{
        "idle"=>Ready?"#15826C":"#AD6C18","waiting"=>"#B47219","busy"=>"#3869BD",_=>"#929DA6"};
    public event PropertyChangedEventHandler? PropertyChanged;
    // WPF Selector keeps selected items in a hash table. View decorations and event
    // subscriptions change while an item is selected and must never affect identity.
    public bool Equals(Session? other)=>other is not null && Id==other.Id;
    public override int GetHashCode()=>StringComparer.Ordinal.GetHashCode(Id);
    internal void SetTree(TreeDecoration value)
    {
        if(tree==value)return;
        tree=value;
        PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
    }
    internal void SetMark(string mark)
    {
        if(Mark==mark)return;
        Mark=mark;
        PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Mark)));
    }
    // Never let WPF's default accessible item name expose the whole backing record.
    public override string ToString()=>$"{Title} · {Group} · {Activity} · {Suffix}";
}
public sealed record Turn(string Role,string Text,bool Clipped,string Stamp,string Key="");
public sealed record Cursor(int Seg,long End,string Binding);
public sealed class Reply {
    public string? Error {get;set;}
    public string Host {get;set;}="";
    public string Source {get;set;}="";
    public string SourcePath {get;set;}="";
    public Dictionary<string,HostSourceInfo> Sources {get;set;}=[];
    public string[] DesktopVersions {get;set;}=[];
    public string? RunningVersion {get;set;}
    public bool AllowedVersionMatch {get;set;}
    public bool WritableDefault {get;set;}
    public List<ModelOption> Models {get;set;}=[];
    public string ModelButton {get;set;}="";
    public bool ModelCallable {get;set;}
    public bool Switched {get;set;}
    public bool Unchanged {get;set;}
    public string Model {get;set;}="";
    public List<Session> Items {get;set;}=[];
    public bool Live {get;set;}
    public int Invalid {get;set;}
    public List<Turn> Rows {get;set;}=[];
    public bool Missing {get;set;}
    public int Foreign {get;set;}
    public int Skipped {get;set;}
    public Cursor? Next {get;set;}
    public int Seg {get;set;}
    public string Current {get;set;}="";
    public string[] Links {get;set;}=[];
    public bool Composer {get;set;}
    public bool Blank {get;set;}
    public bool Logon {get;set;}
    public string Version {get;set;}="";
    public bool Staged {get;set;}
    public bool Cleared {get;set;}
    public bool Selected {get;set;}
    public bool Enabled {get;set;}
    public bool Callable {get;set;}
    public bool Eligible {get;set;}
    public bool Pressed {get;set;}
    public string Ticket {get;set;}="";
    public string Attempt {get;set;}="";
    public string Delivery {get;set;}="none";
}

internal sealed class Connection(HostProfile? host) : IDisposable
{
    static readonly JsonSerializerOptions Format=new(JsonSerializerDefaults.Web);
    // Fixed command. Session identifiers and text only travel as JSON on the pipe.
    const string Bootstrap="""python.exe -I -u -X utf8 -c "import sys,base64;exec(compile(base64.b64decode(sys.stdin.buffer.readline()),'reader.py','exec'))" """; 
    // A connection can never change hosts, even when its SSH process is restarted.
    bool disposed;
    static int starts;
    internal static int ProcessStarts=>Volatile.Read(ref starts);
    Process? ssh;
    Task<string>? diagnostic;
    readonly SemaphoreSlim serial=new(1,1);
    public static bool IsDisconnect(string? code)=>code is "connection" or "host" or "ssh_missing" or "timeout" or "auth" or "unreachable" or "host_key" or "python_missing";

    // Drain the pipe even after the prefix limit. Only a fixed category leaves this method.
    internal static async Task<string> ReadDiagnostic(Stream stderr)
    {
        byte[] prefix=new byte[2048];
        try{
            int n=await stderr.ReadAtLeastAsync(prefix,prefix.Length,throwOnEndOfStream:false).ConfigureAwait(false);
            string text=Encoding.ASCII.GetString(prefix,0,n);
            bool Has(string value)=>text.Contains(value,StringComparison.OrdinalIgnoreCase);
            string code=Has("timed out")?"timeout":
                Has("Host key verification failed")||Has("REMOTE HOST IDENTIFICATION HAS CHANGED")?"host_key":
                Has("Permission denied")?"auth":
                Has("python.exe")||Has("Python was not found")?"python_missing":
                Has("Could not resolve")||Has("Connection refused")||Has("No route")||Has("Network is unreachable")
                    ?"unreachable":"connection";
            if(n==prefix.Length)await stderr.CopyToAsync(Stream.Null).ConfigureAwait(false);
            return code;
        }catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException){
            return "connection";
        }
    }
    internal async Task<string> FailureCode(Exception error)
    {
        if(error is TimeoutException)return "timeout";
        if(error is FileNotFoundException or Win32Exception{NativeErrorCode:2 or 3})return "ssh_missing";
        if(ssh is not Process process||diagnostic is not Task<string> result)return "connection";
        try{
            // Broken stdin and stdout EOF can win the race with the exit notification.
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
            if(process.ExitCode!=0)return await result.WaitAsync(TimeSpan.FromSeconds(1));
        }catch(Exception ex) when(ex is TimeoutException or InvalidOperationException or Win32Exception){}
        return "connection";
    }
    static string Resource(string name)
    {
        using var reader=new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!,Encoding.UTF8);
        return reader.ReadToEnd();
    }
    async Task Start()
    {
        Stop();
        string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"OpenSSH","ssh.exe");
        if(!File.Exists(path)) path=Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh.exe");
        if(!File.Exists(path))throw new FileNotFoundException();
        var info=new ProcessStartInfo(path) {
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,
            CreateNoWindow=true,UseShellExecute=false
        };
        foreach(var arg in HostProfiles.BuildSshArguments(host!,Bootstrap.Trim()))
            info.ArgumentList.Add(arg);
        Interlocked.Increment(ref starts);
        ssh=Process.Start(info)!;
        diagnostic=ReadDiagnostic(ssh.StandardError.BaseStream);
        var input=ssh.StandardInput;
        await input.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(Resource("TailDesk.Reader"))));
        await input.WriteLineAsync(JsonSerializer.Serialize(new{host=Resource("TailDesk.Host"),ui=Resource("TailDesk.UI")}));
    }
    internal static string Encode(HostProfile profile,string source,object request)
    {
        var data=JsonSerializer.SerializeToNode(request,Format)!.AsObject();
        data["expectedHost"]=profile.ExpectedComputerName??"";
        data["sessionSource"]=source;
        data["allowedVersions"]=JsonSerializer.SerializeToNode(profile.EffectiveVersions);
        return data.ToJsonString(Format);
    }

    public Task<HostDoctorReport> Doctor()=>Exchange(new{action="doctor"},host?.SessionSource??"auto",
        line=>JsonSerializer.Deserialize<HostDoctorReport>(line,Format)??throw new IOException(),
        code=>new HostDoctorReport(Error:code));

    public Task<Reply> Call(object request,string source)=>Exchange(request,source,
        line=>JsonSerializer.Deserialize<Reply>(line,Format)??throw new IOException(),
        code=>new Reply{Error=code});

    public Task<JsonElement> Workspace(string action,string id,string source,string path="")
    {
        if(action is not ("fs_list" or "fs_read" or "fs_raw" or "git_status" or "git_diff"))
            throw new ArgumentOutOfRangeException(nameof(action));
        return Exchange(new{action,id,path},source,line=>{
            using var document=JsonDocument.Parse(line);
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new IOException();
            return document.RootElement.Clone();
        },code=>JsonSerializer.SerializeToElement(new{error=code}));
    }

    async Task<T> Exchange<T>(object request,string source,Func<string,T> decode,Func<string,T> failed)
    {
        await serial.WaitAsync();
        try {
            if(disposed||host==null)return failed("connection");
            var payload=Encode(host,source,request);
            if(ssh==null || ssh.HasExited) await Start().WaitAsync(TimeSpan.FromSeconds(20));
            await ssh!.StandardInput.WriteLineAsync(payload).WaitAsync(TimeSpan.FromSeconds(12));
            await ssh.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromSeconds(12));
            var line=await ssh.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(75));
            if(line==null) throw new IOException();
            return decode(line);
        }
        catch(Exception ex) {
            string code=await FailureCode(ex);
            Stop();
            return failed(code);
        }
        finally {serial.Release();}
    }
    public void Dispose(){disposed=true;Stop();}
    void Stop()
    {
        var p=ssh; ssh=null; diagnostic=null;
        if(p==null)return;
        try {p.StandardInput.Close();}catch{}
        try {if(!p.HasExited && !p.WaitForExit(200))p.Kill();}catch{}
        p.Dispose();
    }
}
