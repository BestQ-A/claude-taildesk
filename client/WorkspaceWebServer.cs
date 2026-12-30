using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeTailDesk;

internal sealed class WorkspaceWebServer(Func<string,string,Task<JsonElement>> fetchRaw) : IDisposable
{
    const int HeaderLimit=16*1024, FileLimit=8*1024*1024, CacheLimit=24*1024*1024, CacheEntries=64;
    static readonly TimeSpan CacheAge=TimeSpan.FromSeconds(20);
    static readonly HashSet<string> MediaTypes=new(StringComparer.Ordinal) {
        "text/html","text/css","text/javascript","application/javascript","application/json","image/svg+xml",
        "image/png","image/jpeg","image/gif","image/webp","image/bmp","image/x-icon","image/vnd.microsoft.icon",
        "font/woff","font/woff2","font/ttf","font/otf","text/plain","application/xml","text/xml","text/csv","text/markdown"
    };
    static readonly string SecurityHeaders=
        "X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nCache-Control: no-store\r\n"+
        "Cross-Origin-Resource-Policy: same-origin\r\n"+
        "Content-Security-Policy: default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; "+
        "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; "+
        "object-src 'none'; base-uri 'none'; form-action 'none'; worker-src 'none'; frame-ancestors 'self'\r\n";

    sealed record Resource(string? Error, string Mime="", byte[]? Content=null);
    sealed record Entry(string Path, Resource Resource, long Expires);
    sealed record Selection(string Id, string Token, string Hash, int Generation);
    readonly object gate=new();
    readonly CancellationTokenSource lifetime=new();
    readonly HashSet<TcpClient> clients=[];
    readonly HashSet<int> usedPorts=[];
    readonly Dictionary<string,LinkedListNode<Entry>> cache=new(StringComparer.Ordinal);
    readonly LinkedList<Entry> lru=[];
    readonly Dictionary<(int,string),Task<Resource>> pending=[];
    Selection? active;
    TcpListener? listener;
    int generation, cacheSize;
    bool disposed;

    string Authority => "127.0.0.1:"+Port(listener!);
    static int Port(TcpListener server)=>((IPEndPoint)server.LocalEndpoint).Port;
    public Uri? LoopPrefix
    {
        get {lock(gate)return listener==null||active==null?null:new Uri($"http://{Authority}/w/{active.Token}/");}
    }

    public void SetSession(string? sessionId)
    {
        lock(gate) {
            if(disposed||active?.Id==sessionId)return;
            InvalidateCore();
            CloseListener();
            active=null;
            if(!string.IsNullOrEmpty(sessionId)) {
                var secret=RandomNumberGenerator.GetBytes(32);
                var hash=HMACSHA256.HashData(secret,Encoding.UTF8.GetBytes(sessionId));
                active=new Selection(sessionId,Convert.ToHexStringLower(secret),Convert.ToHexStringLower(hash[..16]),generation);
            }
        }
    }

    public void Invalidate()
    {
        lock(gate) {
            InvalidateCore();
            if(active!=null)active=active with{Generation=generation};
        }
    }

    void InvalidateCore()
    {
        generation++;
        cache.Clear();
        lru.Clear();
        cacheSize=0;
    }

    static bool CleanSegment(string part) => part.Length>0&&part is not "." and not ".."&&
        !part.Any(c=>char.IsControl(c)||c is '/' or '\\' or ':');

    public string BuildUrl(string sessionId,string relPath,string? fragment=null)
    {
        string[] parts=relPath.Split('/');
        if(!parts.All(CleanSegment))throw new ArgumentException("Invalid workspace path",nameof(relPath));
        string encoded=string.Join('/',parts.Select(Uri.EscapeDataString));
        string anchor=string.IsNullOrEmpty(fragment)?"":"#"+Uri.EscapeDataString(fragment.TrimStart('#'));
        lock(gate) {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(active is not { } selection||selection.Id!=sessionId)
                throw new InvalidOperationException("Workspace session is not active");
            if(listener==null) {
                var server=StartListener();
                listener=server;
                _=Accept(server,lifetime.Token);
            }
            return $"http://{Authority}/w/{selection.Token}/{selection.Hash}/{encoded}{anchor}";
        }
    }

    TcpListener StartListener()
    {
        for(int attempt=0;attempt<16;attempt++) {
            var candidate=new TcpListener(IPAddress.Loopback,0);
            candidate.Start(32);
            if(usedPorts.Add(Port(candidate)))return candidate;
            candidate.Stop();
        }
        throw new InvalidOperationException("Unable to allocate a fresh workspace preview port");
    }

    void CloseListener()
    {
        listener?.Stop();
        listener=null;
        foreach(var client in clients)client.Dispose();
        clients.Clear();
    }

    public bool TryGetRelativePath(string url,out string path,out string fragment)
    {
        path=fragment="";
        lock(gate) {
            if(!TryUrl(url,out var uri)||!TryRoute(uri.PathAndQuery,out _,out path))return false;
            fragment=uri.Fragment.Length>0?Uri.UnescapeDataString(uri.Fragment[1..]):"";
            if(path.Contains(active!.Token,StringComparison.OrdinalIgnoreCase)){path=fragment="";return false;}
            if(fragment.Contains(active.Token,StringComparison.OrdinalIgnoreCase))fragment="";
            return true;
        }
    }

    bool TryUrl(string url,out Uri uri)
    {
        if(listener!=null&&Uri.TryCreate(url,UriKind.Absolute,out var parsed)&&
            parsed.Scheme=="http"&&parsed.Authority==Authority&&parsed.UserInfo=="") {
            uri=parsed;
            return true;
        }
        uri=null!;
        return false;
    }

    // Validate the received target before URI canonicalization can erase dot segments.
    bool TryRoute(string target,out Selection selection,out string relative)
    {
        selection=active!;
        relative="";
        if(active==null||target.Contains('#'))return false;
        int query=target.IndexOf('?');
        string[] parts=(query<0?target:target[..query]).Split('/');
        if(parts.Length<5||parts[0]!=""||parts[1]!="w")return false;
        Span<byte> candidate=stackalloc byte[64];
        candidate.Clear();
        bool full=parts[2].Length==candidate.Length;
        if(full)Encoding.ASCII.GetBytes(parts[2],candidate);
        if(!CryptographicOperations.FixedTimeEquals(candidate,Encoding.ASCII.GetBytes(active.Token))||!full||
            !string.Equals(parts[3],active.Hash,StringComparison.Ordinal))return false;
        var decoded=new string[parts.Length-4];
        for(int i=4;i<parts.Length;i++) {
            string part=parts[i];
            for(int j=0;j<part.Length;j++) {
                if(part[j]!='%')continue;
                if(j+2>=part.Length||!Uri.IsHexDigit(part[j+1])||!Uri.IsHexDigit(part[j+2]))return false;
                j+=2;
            }
            string value=Uri.UnescapeDataString(part);
            if(!CleanSegment(value))return false;
            decoded[i-4]=value;
        }
        relative=string.Join('/',decoded);
        return true;
    }

    public async Task<string?> PreflightAsync(string url)
    {
        Task<Resource> load;
        lock(gate) {
            if(!TryUrl(url,out var uri)||!TryRoute(uri.PathAndQuery,out var selection,out string path))return "invalid_path";
            load=GetResource(selection,path);
        }
        return (await load.ConfigureAwait(false)).Error;
    }

    Task<Resource> GetResource(Selection selection,string path)
    {
        // Called while the selection and the cache lock are held.
        if(cache.TryGetValue(path,out var node)) {
            lru.Remove(node);
            if(node.Value.Expires>Environment.TickCount64) {
                lru.AddFirst(node);
                return Task.FromResult(node.Value.Resource);
            }
            cache.Remove(path);
            cacheSize-=node.Value.Resource.Content!.Length;
        }
        var key=(selection.Generation,path);
        if(pending.TryGetValue(key,out var queued))return queued;
        if(pending.Count>=24)return Task.FromResult(new Resource("busy"));
        // Start outside the caller's context. Raw SSH callbacks may dispatch to WPF.
        var token=lifetime.Token;
        var task=Task.Run(()=>Fetch(selection,path,token));
        pending.Add(key,task);
        return task;
    }

    async Task<Resource> Fetch(Selection selection,string path,CancellationToken token)
    {
        Resource result;
        try {
            lock(gate) {
                if(disposed||active!=selection) {
                    pending.Remove((selection.Generation,path));
                    return new Resource("invalid_path");
                }
            }
            var payload=await fetchRaw(selection.Id,path).WaitAsync(TimeSpan.FromSeconds(75),token).ConfigureAwait(false);
            result=Decode(payload);
        }catch(Exception) {
            result=new Resource("read_failed");
        }
        lock(gate) {
            pending.Remove((selection.Generation,path));
            if(disposed||active!=selection)return new Resource("invalid_path");
            if(result.Content is not { } bytes)return result;
            while(cache.Count>=CacheEntries||cacheSize+bytes.Length>CacheLimit) {
                var last=lru.Last!;
                cacheSize-=last.Value.Resource.Content!.Length;
                cache.Remove(last.Value.Path);
                lru.RemoveLast();
            }
            cache.Add(path,lru.AddFirst(new Entry(path,result,Environment.TickCount64+(long)CacheAge.TotalMilliseconds)));
            cacheSize+=bytes.Length;
            return result;
        }
    }

    static Resource Decode(JsonElement payload)
    {
        if(payload.ValueKind!=JsonValueKind.Object)return new Resource("read_failed");
        if(payload.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.String)
            return new Resource(error.GetString()??"read_failed");
        if(!payload.TryGetProperty("mime",out var mimeValue)||mimeValue.ValueKind!=JsonValueKind.String||
            mimeValue.GetString() is not { } mime||!MediaTypes.Contains(mime))
            return new Resource("unsupported_type");
        if(!payload.TryGetProperty("size",out var sizeValue)||sizeValue.ValueKind!=JsonValueKind.Number||
            !sizeValue.TryGetInt32(out int size)||size<0)return new Resource("read_failed");
        if(size>FileLimit)return new Resource("too_large");
        if(!payload.TryGetProperty("base64",out var encoded)||encoded.ValueKind!=JsonValueKind.String||
            encoded.GetString() is not { } base64||base64.Length!=4*((size+2)/3))return new Resource("read_failed");
        byte[] data=Convert.FromBase64String(base64);
        return data.Length==size?new Resource(null,mime,data):new Resource("read_failed");
    }

    async Task Accept(TcpListener server,CancellationToken token)
    {
        try {
            while(!token.IsCancellationRequested) {
                var client=await server.AcceptTcpClientAsync(token).ConfigureAwait(false);
                bool accepted;
                lock(gate) {
                    accepted=!disposed&&listener==server&&clients.Count<24;
                    if(accepted)clients.Add(client);
                }
                if(accepted)_=Serve(server,client,token);
                else client.Dispose();
            }
        }catch(Exception ex) when(ex is SocketException or ObjectDisposedException or OperationCanceledException){}
    }

    async Task Serve(TcpListener server,TcpClient client,CancellationToken token)
    {
        try {
            using var stream=client.GetStream();
            using var headerTimeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            headerTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            string? request=await ReadHeader(stream,headerTimeout.Token).ConfigureAwait(false);
            if(request==null)return;
            string[] rows=request.Split("\r\n",StringSplitOptions.None);
            string[] line=rows[0].Split(' ');
            if(line.Length!=3||line[2] is not "HTTP/1.1" and not "HTTP/1.0") {
                await Respond(stream,400,false,null,token).ConfigureAwait(false);
                return;
            }
            bool head=line[0]=="HEAD";
            if(!head&&line[0]!="GET") {
                await Respond(stream,405,false,null,token).ConfigureAwait(false);
                return;
            }
            var host=rows.Skip(1).Where(r=>r.StartsWith("Host:",StringComparison.OrdinalIgnoreCase)).ToArray();
            Selection? selection=null;
            Task<Resource>? load=null;
            lock(gate) {
                if(!disposed&&listener==server&&host.Length==1&&host[0][5..].Trim()==Authority&&
                    TryRoute(line[1],out var routeSelection,out string path)) {
                    selection=routeSelection;
                    load=GetResource(routeSelection,path);
                }
            }
            if(load==null) {
                await Respond(stream,403,head,null,token).ConfigureAwait(false);
                return;
            }
            var result=await load.WaitAsync(token).ConfigureAwait(false);
            lock(gate) {
                if(active!=selection)result=new Resource("invalid_path");
            }
            int code=result.Error switch {
                null=>200,
                "blocked_secret" or "outside_workspace" or "invalid_path"=>403,
                "missing" or "not_found" or "root_missing" or "not_file"=>404,
                "too_large"=>413,
                "unsupported_type"=>415,
                "busy"=>503,
                _=>502
            };
            await Respond(stream,code,head,result,token).ConfigureAwait(false);
        }catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException){}
        finally {
            lock(gate)clients.Remove(client);
            client.Dispose();
        }
    }

    static async Task<string?> ReadHeader(NetworkStream stream,CancellationToken token)
    {
        var buffer=new byte[HeaderLimit];
        int count=0;
        while(count<buffer.Length) {
            int read=await stream.ReadAsync(buffer.AsMemory(count),token).ConfigureAwait(false);
            if(read==0)return null;
            int end=count+read;
            for(int i=Math.Max(0,count-3);i+3<end;i++) {
                if(buffer[i]==13&&buffer[i+1]==10&&buffer[i+2]==13&&buffer[i+3]==10)
                    return Encoding.ASCII.GetString(buffer,0,i);
            }
            count=end;
        }
        return null;
    }

    static async Task Respond(NetworkStream stream,int code,bool head,Resource? result,CancellationToken token)
    {
        string reason=code switch {
            200=>"OK",400=>"Bad Request",403=>"Forbidden",404=>"Not Found",405=>"Method Not Allowed",
            413=>"Content Too Large",415=>"Unsupported Media Type",502=>"Bad Gateway",_=>"Service Unavailable"
        };
        byte[] bytes=code==200?result!.Content!:[];
        string mime=code==200?result!.Mime:"text/plain";
        if(code==200&&(mime.StartsWith("text/",StringComparison.Ordinal)||
            mime is "application/javascript" or "application/json" or "application/xml" or "image/svg+xml"))
            mime+="; charset=utf-8";
        string allow=code==405?"Allow: GET, HEAD\r\n":"";
        string header=$"HTTP/1.1 {code} {reason}\r\nConnection: close\r\nContent-Type: {mime}\r\n"+
            $"Content-Length: {bytes.Length}\r\n{SecurityHeaders}{allow}\r\n";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header),timeout.Token).ConfigureAwait(false);
        if(!head&&bytes.Length>0)await stream.WriteAsync(bytes,timeout.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock(gate) {
            if(disposed)return;
            disposed=true;
            InvalidateCore();
            active=null;
            lifetime.Cancel();
            CloseListener();
            lifetime.Dispose();
        }
    }
}
