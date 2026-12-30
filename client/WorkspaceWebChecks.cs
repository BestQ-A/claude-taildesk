using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    async Task CheckWorkspaceWeb()
    {
        const string sid="local_00000000-0000-4000-8000-000000000101";
        const string other="local_00000000-0000-4000-8000-000000000102";
        var reads=new System.Collections.Concurrent.ConcurrentQueue<(string Id,string Path)>();
        var delayed=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static JsonElement Raw(string mime,string value)
        {
            byte[] data=Encoding.UTF8.GetBytes(value);
            return JsonSerializer.SerializeToElement(new{size=data.Length,mime,base64=Convert.ToBase64String(data)});
        }
        using var server=new WorkspaceWebServer((id,path)=>{
            reads.Enqueue((id,path));
            if(path=="slow.html"){
                requested.TrySetResult();
                return delayed.Task;
            }
            return Task.FromResult(path switch {
                "实验/coordinates.html"=>Raw("text/html","<script src=\"app.js\"></script><link href=\"app.css\" rel=\"stylesheet\"><a href=\"index.html#summary\">项目</a>"),
                "实验/index.html"=>Raw("text/html","<section id=\"summary\">交付物</section>"),
                "实验/app.js"=>Raw("text/javascript","void 0"),
                "实验/app.css"=>Raw("text/css","body {color: #124d46}"),
                "实验/app.json"=>Raw("application/json","{}"),
                "实验/module.js"=>Raw("application/javascript","// 脚本"),
                "实验/data.xml"=>Raw("application/xml","<root>内容</root>"),
                "实验/icon.svg"=>Raw("image/svg+xml","<svg><title>图标</title></svg>"),
                "实验/logo.png"=>JsonSerializer.SerializeToElement(new{mime="image/png",size=68,
                    base64="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="}),
                "实验/font.woff2"=>Raw("font/woff2","wOF2"),
                "bad.html"=>Raw("text/html; charset=utf-8","invalid raw MIME"),
                ".env"=>JsonSerializer.SerializeToElement(new{error="blocked_secret"}),
                "extract.exe"=>JsonSerializer.SerializeToElement(new{error="unsupported_type"}),
                "oversize.html"=>JsonSerializer.SerializeToElement(new{error="too_large"}),
                _=>JsonSerializer.SerializeToElement(new{error="missing"})
            });
        });
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){
            Timeout=TimeSpan.FromSeconds(12)
        };
        server.SetSession(sid);
        var document=new Uri(server.BuildUrl(sid,"实验/coordinates.html","summary"));
        var prefix=server.LoopPrefix!;
        string token=prefix.Segments[2].Trim('/');
        string scope=document.Segments[3];
        async Task<bool> Status(HttpMethod method,Uri uri,HttpStatusCode expected)
        {
            using var request=new HttpRequestMessage(method,uri);
            using var response=await http.SendAsync(request);
            return response.StatusCode==expected&&response.Headers.CacheControl?.NoStore==true&&
                response.Headers.TryGetValues("X-Content-Type-Options",out var options)&&options.Single()=="nosniff"&&
                response.Headers.TryGetValues("Referrer-Policy",out var policy)&&policy.Single()=="no-referrer"&&
                !response.Headers.Contains("Access-Control-Allow-Origin");
        }
        async Task<bool> RawRejected(string target,string? host=null)
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client=new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback,document.Port,deadline.Token);
            using var stream=client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET {target} HTTP/1.1\r\nHost: {host??document.Authority}\r\nConnection: close\r\n\r\n"),deadline.Token);
            using var reader=new StreamReader(stream,Encoding.ASCII);
            string? status=await reader.ReadLineAsync(deadline.Token);
            return status=="HTTP/1.1 403 Forbidden";
        }
        async Task<bool> Content(Uri uri,string mime,string text)
        {
            using var response=await http.GetAsync(uri);
            var type=response.Content.Headers.ContentType;
            return response.IsSuccessStatusCode&&type?.MediaType==mime&&type.CharSet=="utf-8"&&
                (await response.Content.ReadAsStringAsync()).Contains(text,StringComparison.Ordinal);
        }
        async Task<bool> Binary(string path,string mime)
        {
            using var response=await http.GetAsync(new Uri(document,path));
            return response.IsSuccessStatusCode&&response.Content.Headers.ContentType?.ToString()==mime&&
                response.Content.Headers.ContentLength>0;
        }

        string? previewError=await server.PreflightAsync(document.AbsoluteUri);
        bool local=prefix.Host=="127.0.0.1"&&prefix.Port>0&&token.Length==64&&token.All(Uri.IsHexDigit)&&
            document.AbsoluteUri.Contains("%E5%AE%9E%E9%AA%8C")&&previewError==null&&
            await Status(HttpMethod.Get,document,HttpStatusCode.OK);
        using(var headRequest=new HttpRequestMessage(HttpMethod.Head,document))
        using(var head=await http.SendAsync(headRequest)){
            local&=head.IsSuccessStatusCode&&head.Content.Headers.ContentType is {MediaType:"text/html",CharSet:"utf-8"}&&
                head.Content.Headers.ContentLength>0&&(await head.Content.ReadAsByteArrayAsync()).Length==0&&
                reads.Count(x=>x.Path=="实验/coordinates.html")==1;
        }
        bool postsRejected=true;
        foreach(var method in new[]{HttpMethod.Post,HttpMethod.Put,HttpMethod.Delete})
            postsRejected&=await Status(method,document,HttpStatusCode.MethodNotAllowed);
        string wrong=new string(token[0]=='0'?'1':'0',64);
        bool routeGuards=await Status(HttpMethod.Get,new Uri(document.AbsoluteUri.Replace(token,wrong)),HttpStatusCode.Forbidden)&&
            await Status(HttpMethod.Get,new Uri(document,"/w/"),HttpStatusCode.Forbidden)&&
            await Status(HttpMethod.Get,new Uri(prefix,"unknown/实验/coordinates.html"),HttpStatusCode.Forbidden)&&
            await RawRejected($"{prefix.AbsolutePath}{scope}%2e%2e/.env")&&
            await RawRejected($"{prefix.AbsolutePath}{scope}x/../.env")&&
            await RawRejected($"{prefix.AbsolutePath}{scope}x%5c.env")&&
            await RawRejected(document.AbsolutePath,"example.invalid")&&
            await Status(HttpMethod.Get,new Uri(server.BuildUrl(sid,".env")),HttpStatusCode.Forbidden)&&
            await Status(HttpMethod.Get,new Uri(server.BuildUrl(sid,"missing.html")),HttpStatusCode.NotFound)&&
            await Status(HttpMethod.Get,new Uri(server.BuildUrl(sid,"extract.exe")),HttpStatusCode.UnsupportedMediaType)&&
            await Status(HttpMethod.Get,new Uri(server.BuildUrl(sid,"bad.html")),HttpStatusCode.UnsupportedMediaType)&&
            await Status(HttpMethod.Get,new Uri(server.BuildUrl(sid,"oversize.html")),HttpStatusCode.RequestEntityTooLarge);
        bool decodes=server.TryGetRelativePath(document.AbsoluteUri,out string relativePath,out string fragment);
        bool relative=await Content(document,"text/html","app.js")&&
            await Content(new Uri(document,"app.js"),"text/javascript","void 0")&&
            await Content(new Uri(document,"app.css?build=1"),"text/css","#124d46")&&
            await Content(new Uri(document,"app.json"),"application/json","{}")&&
            await Content(new Uri(document,"module.js"),"application/javascript","脚本")&&
            await Content(new Uri(document,"data.xml"),"application/xml","内容")&&
            await Content(new Uri(document,"icon.svg"),"image/svg+xml","图标")&&
            await Binary("logo.png","image/png")&&await Binary("font.woff2","font/woff2")&&
            await Content(new Uri(document,"index.html#summary"),"text/html","交付物")&&
            new Uri(document,"index.html#summary").Fragment=="#summary"&&
            decodes&&
            relativePath=="实验/coordinates.html"&&fragment=="summary";
        server.Invalidate();
        relative&=await Status(HttpMethod.Get,document,HttpStatusCode.OK)&&reads.Count(x=>x.Path=="实验/coordinates.html")==2;
        Expect("ws_loopback_relative_assets_and_links",relative);

        string[] denied=["file:///C:/x","javascript:alert(1)","vbscript:code","data:text/html,x","cmd:test",
            "ms-msdt:run","edge://settings","about:blank","about:srcdoc","http://127.0.0.1:1/","http://[::ffff:127.0.0.1]/",
            "http://test.localhost/","https://user:password@example.invalid"];
        bool policy=denied.All(s=>!WebPreviewPolicy.IsAllowedNavigationUrl(s,prefix))&&
            WebPreviewPolicy.IsAllowedNavigationUrl(document.AbsoluteUri,prefix)&&
            WebPreviewPolicy.IsAllowedNavigationUrl("https://example.invalid",prefix)&&
            WebPreviewPolicy.IsAllowedNavigationUrl("http://example.invalid",prefix)&&
            !WebPreviewPolicy.IsAllowedNavigationUrl("https://example.invalid/"+token,prefix)&&
            !WebPreviewPolicy.IsAllowedNavigationUrl(new Uri(document,"/wrong-prefix/").AbsoluteUri,prefix)&&
            !WebPreviewPolicy.IsAllowedPageNavigation("https://example.invalid",prefix,document.AbsoluteUri,false)&&
            WebPreviewPolicy.IsAllowedPageNavigation("https://example.invalid",prefix,document.AbsoluteUri,true)&&
            !WebPreviewPolicy.DisplayAddress(new UriBuilder(document){Fragment=token}.Uri.AbsoluteUri,prefix,HostName).Contains(token)&&
            server.TryGetRelativePath(new UriBuilder(document){Fragment=token}.Uri.AbsoluteUri,out _,out string sanitized)&&sanitized=="";
        const string external="https://example.invalid/guide";
        foreach(string frame in new[]{"about:blank","about:srcdoc"}){
            policy&=WebPreviewPolicy.IsAllowedFrameNavigation(frame,prefix,external,false)&&
                WebPreviewPolicy.IsAllowedFrameNavigation(frame,prefix,document.AbsoluteUri,true)&&
                !WebPreviewPolicy.IsAllowedFrameNavigation(frame,prefix,null,true)&&
                !WebPreviewPolicy.IsAllowedFrameNavigation(frame,prefix,"file:///C:/x",false)&&
                !WebPreviewPolicy.IsAllowedFrameNavigation(frame,prefix,external+token,false)&&
                !WebPreviewPolicy.IsAllowedPageNavigation(frame,prefix,external,true)&&
                !WebPreviewPolicy.IsAllowedPageNavigation(frame,prefix,document.AbsoluteUri,false);
        }
        policy&=!WebPreviewPolicy.IsAllowedFrameNavigation("javascript:alert(1)",prefix,external,true)&&
            !WebPreviewPolicy.IsAllowedFrameNavigation("file:///C:/x",prefix,external,false)&&
            !WebPreviewPolicy.IsAllowedFrameNavigation("about:blank#extra",prefix,external,false)&&
            !WebPreviewPolicy.IsAllowedFrameNavigation(external,prefix,document.AbsoluteUri,false)&&
            WebPreviewPolicy.IsAllowedFrameNavigation(external,prefix,document.AbsoluteUri,true)&&
            WebPreviewPolicy.IsAllowedFrameNavigation(external,prefix,external,false)&&
            !WebPreviewPolicy.ShouldNotifyBlocked(false,false)&&WebPreviewPolicy.ShouldNotifyBlocked(false,true)&&
            WebPreviewPolicy.ShouldNotifyBlocked(true,false)&&WebPreviewPolicy.ShouldNotifyBlocked(true,true);
        using var synthetic=new SyntheticWebPreviewHost(()=>prefix);
        int blocked=0;
        synthetic.Blocked+=_=>blocked++;
        bool popups=await synthetic.NavigateNewWindow(document.AbsoluteUri)&&
            !await synthetic.NavigateNewWindow("javascript:alert(1)")&&
            !await synthetic.NavigateNewWindow("https://example.invalid",userInitiated:false)&&
            blocked==2&&synthetic.CurrentUrl==document.AbsoluteUri;
        string address=WebPreviewPolicy.DisplayAddress(synthetic.CurrentUrl,prefix,HostName);
        Expect("ws_webview_scheme_whitelist_and_sandbox",policy&&popups&&address==$"{HostName} / 实验/coordinates.html#summary"&&
            !address.Contains(token,StringComparison.Ordinal));
        string?[] rejected=[..denied,null,"","localhost","127.0.0.1","test.localhost","[::1]","host:8080",
            "example.invalid:8080","example.invalid/x:y","user@example.invalid","example.invalid/path@x",
            "example.invalid/a b","example.invalid/a\u0001b","example.invalid\\path","host/file.txt","host?q=a.b",
            "host#x.y",document.AbsoluteUri,token+".invalid","example.invalid/"+token,external+"?key="+token];
        bool normalized=WebPreviewPolicy.NormalizeExternalAddress("example.invalid/guide",prefix)==external&&
            WebPreviewPolicy.NormalizeExternalAddress("  http://example.invalid:8080/guide  ",prefix)=="http://example.invalid:8080/guide"&&
            WebPreviewPolicy.NormalizeExternalAddress(" example.invalid?q=1#top ",prefix)=="https://example.invalid?q=1#top"&&
            rejected.All(value=>WebPreviewPolicy.NormalizeExternalAddress(value,prefix)==null);
        bool navigated=await synthetic.NavigateAsync(external)&&synthetic.CurrentUrl==external&&synthetic.CanGoBack&&!synthetic.CanGoForward;
        synthetic.GoBack();
        bool back=synthetic.CurrentUrl==document.AbsoluteUri&&synthetic.CanGoForward&&!synthetic.CanGoBack;
        synthetic.GoForward();
        synthetic.Reload();
        Expect("ws_web_address_bar_history_and_external_guard",normalized&&navigated&&back&&synthetic.CurrentUrl==external&&synthetic.ReloadCount==1&&
            WebPreviewPolicy.IsExternalHttpUrl(external,prefix)&&!WebPreviewPolicy.IsExternalHttpUrl(document.AbsoluteUri,prefix)&&
            denied.All(s=>!WebPreviewPolicy.IsExternalHttpUrl(s,prefix)));
        using var fallback=new SyntheticWebPreviewHost(()=>prefix,false);
        bool failed= !await fallback.NavigateAsync(document.AbsoluteUri);
        Expect("ws_runtime_fallback_safe",failed&&!fallback.IsAvailable&&fallback.CurrentUrl==document.AbsoluteUri&&
            ((StackPanel)((Border)fallback.View).Child).Children.OfType<TextBlock>().Any(t=>t.Text.Contains("Runtime 不可用"))&&
            server.TryGetRelativePath(fallback.CurrentUrl!,out string fallbackPath,out _)&&fallbackPath==relativePath);

        string delayedUrl=server.BuildUrl(sid,"slow.html");
        var oldLoad=server.PreflightAsync(delayedUrl);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.SetSession(other);
        var newDocument=new Uri(server.BuildUrl(other,"实验/coordinates.html"));
        delayed.SetResult(Raw("text/html","旧会话结果"));
        var staleRoute=new UriBuilder(document){Port=newDocument.Port}.Uri;
        bool isolated=await oldLoad=="invalid_path"&&newDocument.Port!=document.Port&&
            await Status(HttpMethod.Get,staleRoute,HttpStatusCode.Forbidden)&&await Status(HttpMethod.Get,newDocument,HttpStatusCode.OK)&&
            reads.Any(x=>x.Id==other&&x.Path=="实验/coordinates.html");
        bool oldPortClosed=false;
        try{using var result=await http.GetAsync(document);}
        catch(HttpRequestException){oldPortClosed=true;}
        server.Dispose();
        bool closed=false;
        try{using var result=await http.GetAsync(newDocument);}
        catch(HttpRequestException){closed=true;}
        Expect("ws_loopback_server_security_guards",local&&postsRejected&&routeGuards&&isolated&&oldPortClosed&&closed&&
            !reads.Any(r=>r.Path=="x/../.env"||r.Path=="x\\.env"));
    }
}
